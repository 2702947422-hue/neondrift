namespace NeonDrift.Api.Features.Players;

internal sealed class PlayerKeyRow
{
    /// <summary>游客密钥的 SHA-256；归了账号之后为 null，只认登录令牌。</summary>
    public string? KeyHash { get; init; }
    /// <summary>请求所带的登录令牌属于这个 pid 的账号时为 1。</summary>
    public long ByAccount { get; init; }

    public bool Accepts(string keyHash) => ByAccount == 1 || (keyHash.Length > 0 && KeyHash == keyHash);

    /// <summary>
    /// 能不能用这个 pid。旧页面不会带凭证：pid 从没绑定过（没有行）才可以放行，绑定过的一律要凭证；
    /// 带了凭证却没绑定过，说明客户端漏了绑定，也不放行。
    /// </summary>
    public static bool Allows(PlayerKeyRow? row, string keyHash, bool hasCredential, bool allowUnbound) =>
        row is null ? allowUnbound && !hasCredential : row.Accepts(keyHash);
}

/// <param name="Pid">账号的 pid，客户端改用它。</param>
/// <param name="Friends">这台设备的游客还有几位好友没并进账号；没有可并的为 0。</param>
public sealed record PlayerBoundResponse(bool Ok, string Pid, long Friends);
