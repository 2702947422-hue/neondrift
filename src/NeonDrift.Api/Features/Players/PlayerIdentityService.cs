using System.Text.RegularExpressions;
using MySqlConnector;
using NeonDrift.Api.Configuration;
using NeonDrift.Api.Data;
using NeonDrift.Api.Features.Accounts;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Players;

/// <summary>
/// 证明“这个 pid 是我的”。pid 会随好友列表和房间名单发给别人，不能当凭证用。
/// 游客凭本机随机密钥；pid 归了账号之后密钥作废，只认登录令牌，退出登录或重置密码就立刻失效。
/// </summary>
public sealed partial class PlayerIdentityService
{
    private readonly Database _db;
    private readonly AccountService _accounts;
    private readonly bool _allowUnbound;
    private readonly PassCache _passed = new();

    public PlayerIdentityService(Database db, AccountService accounts, ApiOptions options)
    {
        (_db, _accounts, _allowUnbound) = (db, accounts, options.AllowUnboundPlayers);
        accounts.SessionsRevoked += _passed.Clear;
    }

    [GeneratedRegex(@"^[0-9a-f]{64}\z")]
    private static partial Regex KeyPattern();

    /// <summary>严格校验：必须带对凭证，每次都查库。私信这类隐私内容用它。</summary>
    public OperationHandler Require(OperationHandler next) => Guard(next, allowUnbound: false, cached: false);

    /// <summary>好友、邀请和房间用：校验结果记一分钟；还没打开过新版的玩家（pid 从没绑定过）不带凭证也放行。</summary>
    public OperationHandler RequireOrUnbound(OperationHandler next) => Guard(next, _allowUnbound, cached: true);

    public void RemoveExpired(long now) => _passed.RemoveExpired(now);

    private OperationHandler Guard(OperationHandler next, bool allowUnbound, bool cached) => async (p, now) =>
    {
        var pid = p.PlayerId();
        if (pid.Length == 0) return ApiResult.Error(400, "pid required");

        var (keyHash, token) = (KeyHash(p), AccountService.Token(p));
        var hasCredential = keyHash.Length > 0 || token.Length > 0;
        if (!hasCredential && !allowUnbound) return Missing();

        var tokenHash = token.Length > 0 ? AccountService.HashToken(token) : "";
        var pass = PassCache.Key(pid, keyHash, tokenHash);
        if (cached && _passed.Has(pass, now)) return await next(p, now);

        if (!PlayerKeyRow.Allows(await FindKeyAsync(pid, tokenHash, now), keyHash, hasCredential, allowUnbound))
            return hasCredential ? ApiResult.Error(401, "身份校验没通过，请刷新页面重试") : Missing();
        if (cached) _passed.Add(pass, now);
        return await next(p, now);
    };

    /// <summary>
    /// 游客第一次使用：把 pid 和本机密钥绑定，先到先得。密钥由客户端生成，
    /// 回包丢了用同一把再来一次即可，不会把自己锁在外面。
    /// </summary>
    public async Task<ApiResult> ClaimAsync(Payload p, long now)
    {
        var (pid, keyHash) = Credentials(p);
        return await TryClaimAsync(pid, keyHash, now) ? ApiResult.Ok(new OkResponse()) : Taken();
    }

    /// <summary>登录后领取账号的 pid。账号还没有 pid 时，这台设备的游客 pid 归它（好友和私信一起带走）。</summary>
    public async Task<ApiResult> BindAsync(Payload p, long now)
    {
        var (pid, keyHash) = Credentials(p);
        if (await _accounts.FindUserIdAsync(p, now) is not { } userId) return SessionExpired();

        var mine = await TryClaimAsync(pid, keyHash, now);
        var own = await PidOfAsync(userId);
        if (own is null && mine)
        {
            try
            {
                await _db.ExecuteAsync(
                    "UPDATE lb_player_keys SET user_id = @userId, key_hash = NULL WHERE pid = @pid AND key_hash = @keyHash AND user_id IS NULL",
                    new { userId, pid, keyHash });
            }
            catch (MySqlException e) when (Database.IsDuplicateKey(e))
            {
                // 同一账号的另一台设备刚好先绑上了，用它的
            }
            _passed.Clear();     // 原来的游客密钥作废了
            own = await PidOfAsync(userId);
        }
        if (own is null) return Taken();

        var friends = !mine || SamePid(own, pid) ? 0 : await _db.QueryFirstOrDefaultAsync<long>(
            """
            SELECT COUNT(*) FROM lb_friends f
             WHERE f.owner = @pid AND f.friend <> @own
               AND NOT EXISTS (SELECT 1 FROM lb_friends a WHERE a.owner = @own AND a.friend = f.friend)
            """,
            new { pid, own });
        return ApiResult.Ok(new PlayerBoundResponse(true, own, friends));
    }

    /// <summary>把这台设备游客的好友并进账号。只复制好友关系，游客自己的好友和私信都不动。</summary>
    public async Task<ApiResult> MergeFriendsAsync(Payload p, long now)
    {
        var (pid, keyHash) = Credentials(p);
        if (await _accounts.FindUserIdAsync(p, now) is not { } userId) return SessionExpired();
        if (await PidOfAsync(userId) is not { } own) return ApiResult.Error(409, "账号还没有车手编号，请刷新页面重试");
        if (!await TryClaimAsync(pid, keyHash, now)) return Taken();

        await _db.ExecuteAsync(
            """
            INSERT IGNORE INTO lb_friends (owner, friend, friend_name, ts)
            SELECT @own, friend, friend_name, @now FROM lb_friends WHERE owner = @pid AND friend <> @own;
            INSERT IGNORE INTO lb_friends (owner, friend, friend_name, ts)
            SELECT owner, @own, @name, @now FROM lb_friends WHERE friend = @pid AND owner <> @own;
            """,
            new { own, pid, now, name = p.PlayerName() });
        return ApiResult.Ok(new OkResponse());
    }

    private Task<PlayerKeyRow?> FindKeyAsync(string pid, string tokenHash, long now) =>
        _db.QueryFirstOrDefaultAsync<PlayerKeyRow>(
            """
            SELECT k.key_hash,
                   EXISTS (SELECT 1 FROM lb_user_tokens t
                            WHERE t.token_hash = @tokenHash AND t.user_id = k.user_id AND t.expires_at >= @now) AS by_account
              FROM lb_player_keys k WHERE k.pid = @pid
            """,
            new { pid, now, tokenHash });

    /// <summary>pid 没人绑过就绑给这把密钥；返回它现在是不是归这把密钥。</summary>
    private async Task<bool> TryClaimAsync(string pid, string keyHash, long now)
    {
        var bound = await _db.QueryFirstOrDefaultAsync<string>(
            """
            INSERT IGNORE INTO lb_player_keys (pid, key_hash, created_at) VALUES (@pid, @keyHash, @now);
            SELECT key_hash FROM lb_player_keys WHERE pid = @pid;
            """,
            new { pid, keyHash, now });
        _passed.Remove(PassCache.Key(pid, "", ""));     // 已经绑定了，不带凭证的请求立刻不再放行
        return bound == keyHash;
    }

    private Task<string?> PidOfAsync(long userId) =>
        _db.QueryFirstOrDefaultAsync<string>("SELECT pid FROM lb_player_keys WHERE user_id = @userId", new { userId });

    private static (string Pid, string KeyHash) Credentials(Payload p)
    {
        var (pid, keyHash) = (p.PlayerId(), KeyHash(p));
        if (pid.Length == 0) throw new ApiException(400, "pid required");
        if (keyHash.Length == 0) throw new ApiException(400, "密钥格式不对");
        return (pid, keyHash);
    }

    /// <summary>密钥是 32 字节随机数（64 位十六进制），猜不出来，存普通 SHA-256 就够；格式不对返回空串。</summary>
    private static string KeyHash(Payload p) =>
        p.Text("key", 80) is var key && KeyPattern().IsMatch(key) ? AccountService.HashToken(key) : "";

    // pid 列大小写不敏感，口径要一致
    private static bool SamePid(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static ApiResult Missing() => ApiResult.Error(401, "缺少身份凭证，请刷新页面更新游戏");

    private static ApiResult Taken() => ApiResult.Error(403, "这个车手编号已经绑定了别的设备");

    private static ApiResult SessionExpired() => ApiResult.Error(401, AccountService.SessionExpired);
}
