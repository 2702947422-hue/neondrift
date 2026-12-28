using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using MySqlConnector;
using NeonDrift.Api.Data;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Accounts;

/// <summary>账号：注册、登录、云存档、密保找回。数据库只保存令牌的 SHA-256。</summary>
public sealed partial class AccountService(Database db, SecretHasher hasher)
{
    private const long TokenTtlMs = 180 * 86_400_000L;
    private const int MaxSaveChars = 280_000;
    internal const string SessionExpired = "登录已过期，请重新登录";

    /// <summary>有登录令牌被主动作废（退出登录、重置密码），缓存着校验结果的地方要重新查。</summary>
    internal event Action? SessionsRevoked;

    private static readonly JsonSerializerOptions CompactJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"^[\u4e00-\u9fa5A-Za-z0-9_]{3,16}\z")]
    private static partial Regex UsernamePattern();

    public Task<ApiResult> HandleAsync(string op, Payload p, long now) => op switch
    {
        "authregister" => RegisterAsync(p, now),
        "authlogin" => LoginAsync(p, now),
        "authload" => LoadAsync(p, now),
        "authsave" => SaveAsync(p, now),
        "authlogout" => LogoutAsync(p),
        "authsecq" => SecurityQuestionAsync(p),
        "authreset" => ResetPasswordAsync(p, now),
        "authchangepwd" => ChangePasswordAsync(p, now),
        _ => Task.FromResult(Fail(400, "unknown auth op")),
    };

    private async Task<ApiResult> RegisterAsync(Payload p, long now)
    {
        var (username, password) = (Username(p), p.Secret("password"));
        var question = JsCoercion.Trim(p.Text("secq", 60));
        var answer = NormalizeAnswer(p.Secret("seca"));
        if (!UsernamePattern().IsMatch(username)) return Fail(400, "用户名需 3-16 位，可用字母、数字、下划线或中文");
        if (password.Length < 6) return Fail(400, "密码长度需为 6-64 位");
        if (question.Length == 0) return Fail(400, "请选择或填写密保问题");
        if (answer.Length == 0) return Fail(400, "请填写密保答案");

        var hashes = await Task.WhenAll(hasher.HashAsync(password), hasher.HashAsync(answer));
        long userId;
        try
        {
            userId = await db.QueryFirstOrDefaultAsync<long>(
                """
                INSERT INTO lb_users (username, pass_hash, sec_q, sec_a_hash, created_at, updated_at)
                VALUES (@username, @passHash, @question, @answerHash, @now, @now);
                SELECT LAST_INSERT_ID();
                """,
                new { username, question, now, passHash = hashes[0], answerHash = hashes[1] });
        }
        catch (MySqlException e) when (Database.IsDuplicateKey(e))
        {
            return Fail(400, "用户名已注册");
        }

        return ApiResult.Ok(new AccountResponse
        {
            Token = await IssueTokenAsync(userId, now), User = new UserInfo(username), IncludeSave = true,
        });
    }

    private async Task<ApiResult> LoginAsync(Payload p, long now)
    {
        var user = await db.QueryFirstOrDefaultAsync<UserRow>(
            "SELECT id, username, pass_hash, save_data, save_ts FROM lb_users WHERE username = @username LIMIT 1",
            new { username = Username(p) });
        if (user is null || !await hasher.VerifyAsync(p.Secret("password"), user.PassHash)) return Fail(401, "用户名或密码不正确");

        return ApiResult.Ok(new AccountResponse
        {
            Token = await IssueTokenAsync(user.Id, now), User = new UserInfo(user.Username),
            IncludeSave = true, CloudSave = CloudSave.From(user),
        });
    }

    private async Task<ApiResult> LoadAsync(Payload p, long now)
    {
        var user = await AuthenticateAsync(p, now, renew: true, "u.id, u.username, u.save_data, u.save_ts");
        if (user is null) return Fail(401, SessionExpired);
        return ApiResult.Ok(new AccountResponse
        {
            User = new UserInfo(user.Username), IncludeSave = true, CloudSave = CloudSave.From(user),
        });
    }

    private async Task<ApiResult> SaveAsync(Payload p, long now)
    {
        // 存档可以是对象，也可以是序列化后的 JSON 字符串
        var data = p["data"];
        if (data.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var parsed = JsonDocument.Parse(JsCoercion.ToText(data), new JsonDocumentOptions { MaxDepth = 512 });
                data = parsed.RootElement.Clone();
            }
            catch (JsonException) { return Fail(400, "存档格式错误"); }
        }
        if (data.ValueKind != JsonValueKind.Object) return Fail(400, "存档格式错误");

        // 原文直接入库；只有原文超长时才重新紧凑序列化，排除缩进和转义造成的虚高
        var json = data.GetRawText();
        if (json.Length > MaxSaveChars) json = JsonSerializer.Serialize(data, CompactJson);
        if (json.Length > MaxSaveChars) return Fail(400, "存档过大");

        var user = await AuthenticateAsync(p, now, renew: true, "u.id");
        if (user is null) return Fail(401, SessionExpired);

        var ts = new Payload(data).Number("ts");
        if (double.IsNaN(ts) || ts == 0) ts = now;
        await db.ExecuteAsync(
            "UPDATE lb_users SET save_data = @json, save_ts = @ts, updated_at = @now WHERE id = @id",
            new { json, ts = Database.Numeric(ts), now, id = user.Id });
        return ApiResult.Ok(new AccountResponse { Ts = ts });
    }

    private async Task<ApiResult> LogoutAsync(Payload p)
    {
        var token = Token(p);
        if (token.Length > 0 && await DeleteTokenAsync(HashToken(token)) > 0) SessionsRevoked?.Invoke();
        return ApiResult.Ok(new AccountResponse());
    }

    private async Task<ApiResult> SecurityQuestionAsync(Payload p)
    {
        var question = await db.QueryFirstOrDefaultAsync<string>(
            "SELECT sec_q FROM lb_users WHERE username = @username LIMIT 1", new { username = Username(p) });
        return string.IsNullOrEmpty(question) ? Fail(404, "没有这个账号") : ApiResult.Ok(new AccountResponse { Q = question });
    }

    private async Task<ApiResult> ResetPasswordAsync(Payload p, long now)
    {
        var password = p.Secret("password");
        if (password.Length < 6) return Fail(400, "新密码长度需为 6-64 位");

        var user = await db.QueryFirstOrDefaultAsync<UserRow>(
            "SELECT id, sec_a_hash FROM lb_users WHERE username = @username LIMIT 1", new { username = Username(p) });
        if (user is null || !await hasher.VerifyAsync(NormalizeAnswer(p.Secret("seca")), user.SecAHash)) return Fail(400, "密保答案不正确");

        // 重置密码后踢掉所有已登录设备
        await db.ExecuteAsync(
            "UPDATE lb_users SET pass_hash = @hash, updated_at = @now WHERE id = @id; DELETE FROM lb_user_tokens WHERE user_id = @id",
            new { hash = await hasher.HashAsync(password), now, id = user.Id });
        SessionsRevoked?.Invoke();
        return ApiResult.Ok(new AccountResponse());
    }

    private async Task<ApiResult> ChangePasswordAsync(Payload p, long now)
    {
        var user = await AuthenticateAsync(p, now, renew: false, "u.id, u.pass_hash");
        if (user is null) return Fail(400, SessionExpired);
        if (!await hasher.VerifyAsync(p.Secret("old"), user.PassHash)) return Fail(400, "原密码不正确");

        var password = p.Secret("password");
        if (password.Length < 6) return Fail(400, "新密码长度需为 6-64 位");
        await db.ExecuteAsync("UPDATE lb_users SET pass_hash = @hash, updated_at = @now WHERE id = @id",
            new { hash = await hasher.HashAsync(password), now, id = user.Id });
        return ApiResult.Ok(new AccountResponse());
    }

    // ---------------------------------------------------------------- 令牌

    /// <summary>请求所带令牌对应的账号 ID；未登录或已过期返回 null。</summary>
    internal async Task<long?> FindUserIdAsync(Payload p, long now) =>
        (await AuthenticateAsync(p, now, renew: true, "u.id"))?.Id;

    /// <param name="columns">要读取的列（代码内常量）；存档很大，不需要时不要带上。</param>
    private async Task<UserRow?> AuthenticateAsync(Payload p, long now, bool renew, string columns)
    {
        var token = Token(p);
        if (token.Length == 0) return null;
        var hash = HashToken(token);

        var renewSql = renew
            ? "UPDATE lb_user_tokens SET last_at = @now, expires_at = @expiresAt WHERE token_hash = @hash AND expires_at >= @now;"
            : "";
        var user = await db.QueryFirstOrDefaultAsync<UserRow>(
            $"{renewSql} SELECT {columns}, t.expires_at FROM lb_user_tokens t JOIN lb_users u ON u.id = t.user_id WHERE t.token_hash = @hash LIMIT 1",
            new { hash, now, expiresAt = now + TokenTtlMs });
        if (user is null || user.ExpiresAt >= now) return user;

        await DeleteTokenAsync(hash);
        return null;
    }

    private async Task<string> IssueTokenAsync(long userId, long now)
    {
        var token = RandomNumberGenerator.GetHexString(64, lowercase: true);
        await db.ExecuteAsync(
            "INSERT INTO lb_user_tokens (token_hash, user_id, created_at, last_at, expires_at) VALUES (@hash, @userId, @now, @now, @expiresAt)",
            new { hash = HashToken(token), userId, now, expiresAt = now + TokenTtlMs });
        return token;
    }

    private Task<int> DeleteTokenAsync(string hash) =>
        db.ExecuteAsync("DELETE FROM lb_user_tokens WHERE token_hash = @hash", new { hash });

    internal static string HashToken(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal static string Token(Payload p) => p.Text("token", 80);

    private static string Username(Payload p) => JsCoercion.Trim(p.Text("username", 24));

    /// <summary>密保答案忽略大小写和所有空白。</summary>
    private static string NormalizeAnswer(string s) =>
        string.Concat(s.ToLowerInvariant().Where(c => !JsCoercion.IsSpace(c)));

    private static ApiResult Fail(int status, string message) => new(status, new AccountResponse { Ok = false, Err = message });
}
