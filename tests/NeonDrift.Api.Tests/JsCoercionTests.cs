using System.Text.Json;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Tests;

/// <summary>期望值全部由 Node 实际运行得到。</summary>
public class JsCoercionTests
{
    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;

    [Theory]
    [InlineData(1, "1")]
    [InlineData(1.5, "1.5")]
    [InlineData(1e21, "1e+21")]
    [InlineData(1e-7, "1e-7")]
    [InlineData(123456789012345680000d, "123456789012345680000")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(-0.5, "-0.5")]
    [InlineData(1d / 3, "0.3333333333333333")]
    [InlineData(5e-324, "5e-324")]
    [InlineData(1.7976931348623157e308, "1.7976931348623157e+308")]
    [InlineData(100, "100")]
    [InlineData(1e20, "100000000000000000000")]
    [InlineData(12.34e-5, "0.0001234")]
    public void NumberToText_MatchesJavaScript(double value, string expected) =>
        Assert.Equal(expected, JsCoercion.NumberToText(value));

    [Theory]
    [InlineData("null", 0)]
    [InlineData("\"\"", 0)]
    [InlineData("true", 1)]
    [InlineData("\" 82000 \"", 82000)]
    [InlineData("\"0x10\"", 16)]
    [InlineData("\"5.\"", 5)]
    [InlineData("\".5e1\"", 5)]
    [InlineData("[]", 0)]
    [InlineData("[7]", 7)]
    [InlineData("\"-Infinity\"", double.NegativeInfinity)]
    [InlineData("{}", double.NaN)]
    [InlineData("[1,2]", double.NaN)]
    [InlineData("\"12abc\"", double.NaN)]
    [InlineData("\"NaN\"", double.NaN)]
    [InlineData("\"1 2\"", double.NaN)]
    [InlineData("\"0xZZ\"", double.NaN)]
    public void ToNumber_MatchesJavaScript(string json, double expected) =>
        Assert.Equal(expected, JsCoercion.ToNumber(Json(json)));

    [Theory]
    [InlineData("\"7abc\"", 7d)]
    [InlineData("3.9", 3d)]
    [InlineData("\"-5\"", -5d)]
    [InlineData("\"abc\"", null)]
    [InlineData("null", null)]
    public void ParseLeadingInt_MatchesParseInt(string json, double? expected) =>
        Assert.Equal(expected, JsCoercion.ParseLeadingInt(Json(json)));

    [Theory]
    [InlineData(2.5, 3)]
    [InlineData(-2.5, -2)]
    [InlineData(-0.6, -1)]
    public void Round_BreaksTiesUpward(double value, double expected) => Assert.Equal(expected, JsCoercion.Round(value));
}
