using System.Text.Json;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Tests;

public class PayloadTests
{
    private static Payload Of(string json) => new(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void Text_StripsControlCharsThenTruncates() =>
        Assert.Equal("abcd", Of("""{"v":"a\u0001b\tcdef"}""").Text("v", 4));

    [Fact]
    public void Text_TreatsFalsyAsMissing_TextOrEmptyDoesNot()
    {
        var p = Of("""{"v":0}""");
        Assert.Equal("neon", p.Text("v", 8, "neon"));
        Assert.Equal("0", p.TextOrEmpty("v", 8));
    }

    [Theory]
    [InlineData("""{"v":"\ud83d"}""")]            // 客户端已经切开的半个 emoji
    [InlineData("""{"v":"\ud83d\ude00"}""")]      // 由服务端截断切开
    public void Text_NeverReturnsLoneSurrogates(string json) => Assert.Equal("\uFFFD", Of(json).Text("v", 1));

    [Theory]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("\"str\"")]
    public void NonObjectBody_BehavesLikeEmptyObject(string json)
    {
        Assert.False(Of(json).Has("op"));
        Assert.Equal("车手", Of(json).PlayerName());
    }

    [Theory]
    [InlineData("""{"to":["pA","",null,"x y!z","pB"]}""", "pA|xyz|pB")]
    [InlineData("""{"to":"pA,pB"}""", "pA|pB")]
    [InlineData("""{"to":[12,13]}""", "12|13")]
    [InlineData("{}", "")]
    public void Ids_AcceptsArrayOrCsv(string json, string expected) =>
        Assert.Equal(expected, string.Join('|', Of(json).Ids("to", 5)));

    [Fact]
    public void RoomCode_IsNormalized() => Assert.Equal("AB2C", Of("""{"code":" ab-2c "}""").RoomCode());
}
