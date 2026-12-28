using System.Collections.Concurrent;

namespace NeonDrift.Api.Features.Players;

/// <summary>
/// 刚校验通过的身份，一分钟内不再查库：房间心跳每人每秒 1 次、实时位置每秒 8 次，次次查库撑不住。
/// 只记通过的；退出登录、重置密码、编号归了账号时会提前清掉。
/// </summary>
internal sealed class PassCache
{
    public const long TtlMs = 60_000;

    private readonly ConcurrentDictionary<string, long> _until = new(StringComparer.Ordinal);

    // pid 列大小写不敏感，这里也统一成小写
    public static string Key(string pid, string keyHash, string tokenHash) => $"{pid.ToLowerInvariant()}|{keyHash}|{tokenHash}";

    public bool Has(string key, long now) => _until.TryGetValue(key, out var until) && now < until;

    public void Add(string key, long now) => _until[key] = now + TtlMs;

    public void Remove(string key) => _until.TryRemove(key, out _);

    public void Clear() => _until.Clear();

    public void RemoveExpired(long now)
    {
        foreach (var (key, until) in _until)
            if (until <= now) _until.TryRemove(key, out _);
    }
}
