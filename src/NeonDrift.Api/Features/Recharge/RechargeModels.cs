using System.Text.Json.Serialization;

namespace NeonDrift.Api.Features.Recharge;

internal sealed class WalletRow
{
    public long CpBalance { get; init; }
    public long TotalCnyFen { get; init; }
}

internal sealed class OrderRow
{
    public long Id { get; init; }
    public long UserId { get; init; }
    public string OrderNo { get; init; } = "";
    public long AmountFen { get; init; }
    public long Cp { get; init; }
    public string Channel { get; init; } = "";
    public string Status { get; init; } = "";
    public string TradeNo { get; init; } = "";
    public long CreatedAt { get; init; }
    public long PaidAt { get; init; }
}

public sealed record Order(
    string OrderNo, long AmountFen, decimal AmountYuan, long Cp, string Channel, string Status,
    string TradeNo, long CreatedAt, long PaidAt)
{
    internal static Order From(OrderRow o) =>
        new(o.OrderNo, o.AmountFen, RechargeService.ToYuan(o.AmountFen), o.Cp, o.Channel, o.Status, o.TradeNo, o.CreatedAt, o.PaidAt);
}

/// <param name="Rate">1 元兑换多少点券。</param>
/// <param name="MockEnabled">演示支付是否开放，前端据此决定能否下单。</param>
public sealed record WalletResponse(long Cp, long TotalFen, int Rate, bool MockEnabled, IReadOnlyList<Order> Orders, bool Ok = true);

public sealed record OrderListResponse(IReadOnlyList<Order> Orders, bool Ok = true);

public sealed record OrderCreatedResponse(
    string OrderNo, long AmountFen, decimal AmountYuan, long Cp, string Channel, string Status = "pending", bool Ok = true);

/// <param name="Idempotent">订单之前已经支付过，本次没有重复到账。</param>
/// <param name="Cp">支付后的点券余额。</param>
/// <param name="Gained">这笔订单对应的点券数。</param>
public sealed record PaymentResponse(bool Idempotent, long Cp, long Gained, Order Order, bool Ok = true);

public sealed record RechargeError(
    string Err,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Channel = null,
    bool Ok = false);
