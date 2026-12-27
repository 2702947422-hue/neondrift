using System.Text;
using System.Text.Json;
using NeonDrift.Api.Features.Recharge;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Tests;

public class RechargeTests
{
    private static Payload Of(string json) => new(JsonDocument.Parse(json).RootElement);
    private static string Json(object body) => Encoding.UTF8.GetString(ApiResult.Ok(body).ToJson());

    [Theory]
    [InlineData("""{"amountYuan":30}""", 3000)]
    [InlineData("""{"amountYuan":"6.5"}""", 650)]
    [InlineData("""{"amountYuan":19.99}""", 1999)]
    [InlineData("""{"amountFen":100}""", 100)]
    [InlineData("""{"amountFen":500000,"amountYuan":1}""", 500000)]
    [InlineData("""{"amountFen":"","amountYuan":1}""", 100)]
    [InlineData("""{"amountFen":null,"amountYuan":1}""", 100)]
    public void AmountFen_AcceptsFenOrYuan(string json, int expected) =>
        Assert.Equal(expected, RechargeService.AmountFen(Of(json)));

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"amountYuan":0.99}""")]
    [InlineData("""{"amountYuan":5000.01}""")]
    [InlineData("""{"amountYuan":-30}""")]
    [InlineData("""{"amountYuan":"abc"}""")]
    [InlineData("""{"amountYuan":1e999}""")]
    [InlineData("""{"amountFen":0,"amountYuan":30}""")]
    public void AmountFen_RejectsOutOfRange(string json) => Assert.Null(RechargeService.AmountFen(Of(json)));

    [Fact]
    public void OrderNo_UsesBeijingTimeAndIsUnique()
    {
        var now = new DateTimeOffset(2026, 12, 26, 16, 30, 5, TimeSpan.Zero).ToUnixTimeMilliseconds();
        Assert.Matches("^ND20261227003005[0-9a-f]{8}$", RechargeService.NewOrderNo(now));
        Assert.NotEqual(RechargeService.NewOrderNo(now), RechargeService.NewOrderNo(now));
    }

    [Fact]
    public void Responses_KeepClientFieldNames()
    {
        var order = Order.From(new OrderRow
        {
            Id = 9, UserId = 1, OrderNo = "ND1", AmountFen = 650, Cp = 650, Channel = "mock", Status = "paid", TradeNo = "MOCK1", CreatedAt = 1, PaidAt = 2,
        });
        const string json = """{"orderNo":"ND1","amountFen":650,"amountYuan":6.5,"cp":650,"channel":"mock","status":"paid","tradeNo":"MOCK1","createdAt":1,"paidAt":2}""";
        Assert.Equal($$"""{"idempotent":false,"cp":900,"gained":650,"order":{{json}},"ok":true}""", Json(new PaymentResponse(false, 900, 650, order)));
        Assert.Equal($$"""{"cp":900,"totalFen":650,"rate":100,"mockEnabled":true,"orders":[{{json}}],"ok":true}""",
            Json(new WalletResponse(900, 650, 100, true, [order])));
        Assert.Equal("""{"err":"演示支付已关闭","ok":false}""", Json(new RechargeError("演示支付已关闭")));
    }

    [Theory]
    [InlineData(3000, "30")]
    [InlineData(650, "6.5")]
    [InlineData(1999, "19.99")]
    public void Yuan_HasNoTrailingZeros(long fen, string expected) => Assert.Equal(expected, RechargeService.ToYuan(fen).ToString(System.Globalization.CultureInfo.InvariantCulture));
}
