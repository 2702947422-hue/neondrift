using NeonDrift.Api.Features.Accounts;

namespace NeonDrift.Api.Tests;

public class SecretHasherTests
{
    private readonly SecretHasher _hasher = new();

    /// <summary>由旧 Node 版 crypto.scryptSync 生成的哈希：老账号必须能直接登录。</summary>
    [Theory]
    [InlineData("secret123", "scrypt$00112233445566778899aabbccddeeff$268cee2f60dcd0352da48e7fed5751ac7a8b71f884fd5e9d82b6b8835fe8f0a621cb7b6d7caade085adaef2756e9f8d0778a52edbbc6500144ff440a4749a9c1")]
    [InlineData("密码😀", "scrypt$ffeeddccbbaa99887766554433221100$47736b1ac68ef845faa0f0f037ec6d3c9a9597cec7d7c5b4e9c07ea783c03045c33a2aa99e184885c168a95b420b889c8a21588c37f94e1c92eef43323d7e365")]
    public async Task Verify_AcceptsHashesFromNodeBackend(string secret, string stored)
    {
        Assert.True(await _hasher.VerifyAsync(secret, stored));
        Assert.False(await _hasher.VerifyAsync(secret + "x", stored));
    }

    [Fact]
    public async Task Hash_RoundTrips()
    {
        var stored = await _hasher.HashAsync("abc123");
        Assert.Matches(@"^scrypt\$[0-9a-f]{32}\$[0-9a-f]{128}$", stored);
        Assert.True(await _hasher.VerifyAsync("abc123", stored));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("md5$a$b")]
    [InlineData("scrypt$a$zz")]
    public async Task Verify_RejectsMalformedHashes(string? stored) => Assert.False(await _hasher.VerifyAsync("x", stored));
}
