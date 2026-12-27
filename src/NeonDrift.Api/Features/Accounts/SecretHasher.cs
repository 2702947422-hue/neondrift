using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;

namespace NeonDrift.Api.Features.Accounts;

/// <summary>
/// 密码 / 密保答案哈希。格式 scrypt$盐$摘要 与旧 Node 版（crypto.scryptSync 默认参数）完全兼容，老账号无需迁移。
/// </summary>
public sealed class SecretHasher
{
    private const int N = 16384, R = 8, P = 1, DigestLength = 64;

    // 每次计算占 16MB 内存、几十毫秒 CPU：限制并发，登录洪峰不会拖垮房间心跳
    private readonly SemaphoreSlim _slots = new(Math.Max(1, Environment.ProcessorCount / 2));

    public async Task<string> HashAsync(string secret)
    {
        // 注意：盐是十六进制“文本”的字节，不是解码后的字节
        var salt = RandomNumberGenerator.GetHexString(32, lowercase: true);
        return $"scrypt${salt}${Convert.ToHexStringLower(await DeriveAsync(secret, salt))}";
    }

    public async Task<bool> VerifyAsync(string secret, string? stored)
    {
        if (stored?.Split('$') is not ["scrypt", var salt, { Length: DigestLength * 2 } hex]) return false;
        byte[] expected;
        try { expected = Convert.FromHexString(hex); }
        catch (FormatException) { return false; }
        return CryptographicOperations.FixedTimeEquals(await DeriveAsync(secret, salt), expected);
    }

    private async Task<byte[]> DeriveAsync(string secret, string salt)
    {
        await _slots.WaitAsync();
        try
        {
            return await Task.Run(() => SCrypt.Generate(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(salt), N, R, P, DigestLength));
        }
        finally
        {
            _slots.Release();
        }
    }
}
