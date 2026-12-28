using MySqlConnector;

namespace NeonDrift.Api.Configuration;

/// <summary>
/// 运行配置。变量名与旧 Node 版完全一致，现有的 api.env 可以直接沿用。
/// </summary>
/// <param name="PayMockEnabled">演示支付（不花钱直接到账点券）。变量 PAY_MOCK_ENABLED=0 时关闭。</param>
/// <param name="AllowUnboundPlayers">从没绑定过的 pid 不带凭证也能用好友和房间，照顾还没刷新的旧页面。变量 IDENTITY_ALLOW_UNBOUND=0 时关闭。</param>
public sealed record ApiOptions(string Host, int Port, string CorsOrigin, string ConnectionString, bool PayMockEnabled, bool AllowUnboundPlayers)
{
    /// <summary>云存档上限约 280KB，1MB 足够。</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    public static ApiOptions FromEnvironment(IConfiguration env)
    {
        var db = new MySqlConnectionStringBuilder
        {
            Server = Text(env, "DB_HOST", "127.0.0.1"),
            Port = (uint)Number(env, "DB_PORT", 3306),
            UserID = Text(env, "DB_USER", "neondrift"),
            Password = env["DB_PASSWORD"] ?? "",
            Database = Text(env, "DB_NAME", "neondrift"),
            MaximumPoolSize = (uint)Math.Max(1, Number(env, "DB_POOL", 10)),
            SslMode = Enum.TryParse<MySqlSslMode>(env["DB_SSL_MODE"], ignoreCase: true, out var ssl) ? ssl : MySqlSslMode.Preferred,
            // MySQL 8 默认的 caching_sha2_password 在非 TLS 内网连接上需要取公钥
            AllowPublicKeyRetrieval = true,
            // 代码不使用任何会话级状态，关掉归还时的会话重置，每个请求省一次往返
            ConnectionReset = false,
            // UPDATE 返回“匹配行数”而不是“实际变化行数”
            UseAffectedRows = false,
        };

        return new ApiOptions(
            Text(env, "HOST", "127.0.0.1"),
            Number(env, "PORT", 8787),
            Text(env, "CORS_ORIGIN", "*"),
            db.ConnectionString,
            env["PAY_MOCK_ENABLED"] != "0",
            env["IDENTITY_ALLOW_UNBOUND"] != "0");
    }

    private static string Text(IConfiguration env, string key, string fallback) =>
        env[key] is { Length: > 0 } value ? value : fallback;

    private static int Number(IConfiguration env, string key, int fallback) =>
        int.TryParse(env[key], out var value) ? value : fallback;
}
