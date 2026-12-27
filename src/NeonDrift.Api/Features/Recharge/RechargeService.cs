using System.Security.Cryptography;
using Dapper;
using NeonDrift.Api.Configuration;
using NeonDrift.Api.Data;
using NeonDrift.Api.Features.Accounts;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Recharge;

/// <summary>
/// 点券充值：1 元 = 100 点券。余额、订单、流水都以数据库为准，客户端不能自报到账。
/// 目前只有演示支付；接入微信 / 支付宝时，在回调验签通过后调用 <see cref="PayAsync"/> 即可，
/// 同一订单重复确认只会到账一次。
/// </summary>
public sealed class RechargeService(Database db, AccountService accounts, ApiOptions options)
{
    private const int CpPerYuan = 100;
    private const int MinFen = 100;      // 单笔最低 1 元
    private const int MaxFen = 500_000;  // 单笔最高 5000 元
    private const string OrderColumns = "id, user_id, order_no, amount_fen, cp, channel, status, trade_no, created_at, paid_at";
    private const string EnsureWallet =
        "INSERT IGNORE INTO nd_wallet (user_id, cp_balance, total_cny_fen, updated_at) VALUES (@userId, 0, 0, @now)";
    private const string RecentOrders =
        $"SELECT {OrderColumns} FROM nd_orders WHERE user_id = @userId ORDER BY id DESC LIMIT 50";

    public async Task<ApiResult> HandleAsync(string op, Payload p, long now)
    {
        if (await accounts.FindUserIdAsync(p, now) is not { } userId) return Fail(401, AccountService.SessionExpired);
        return op switch
        {
            "recharge_balance" => await BalanceAsync(userId, now),
            "recharge_create" => await CreateOrderAsync(userId, p, now),
            "recharge_pay_mock" => await PayMockAsync(userId, p, now),
            "recharge_orders" => ApiResult.Ok(new OrderListResponse(await OrdersAsync(userId))),
            _ => Fail(400, "unknown recharge op"),
        };
    }

    private Task<ApiResult> BalanceAsync(long userId, long now) => db.QueryMultipleAsync(
        $"{EnsureWallet}; SELECT cp_balance, total_cny_fen FROM nd_wallet WHERE user_id = @userId; {RecentOrders}",
        new { userId, now },
        async grid =>
        {
            var wallet = await grid.ReadFirstOrDefaultAsync<WalletRow>() ?? new WalletRow();
            var orders = (await grid.ReadAsync<OrderRow>()).Select(Order.From).ToList();
            return ApiResult.Ok(new WalletResponse(wallet.CpBalance, wallet.TotalCnyFen, CpPerYuan, options.PayMockEnabled, orders));
        });

    private async Task<List<Order>> OrdersAsync(long userId) =>
        (await db.QueryAsync<OrderRow>(RecentOrders, new { userId })).ConvertAll(Order.From);

    private async Task<ApiResult> CreateOrderAsync(long userId, Payload p, long now)
    {
        if (AmountFen(p) is not { } fen) return Fail(400, "充值金额需在 1 ~ 5000 元之间");

        // 真实渠道需要商户号和异步回调；没配置前明确拒绝，不生成无法支付的订单
        if (p.Text("channel", 16) is "wechat" or "alipay")
            return new ApiResult(503, new RechargeError("微信 / 支付宝支付尚未开通，当前可使用演示支付", p.Text("channel", 16)));
        if (!options.PayMockEnabled) return Fail(503, "演示支付已关闭");

        var order = new OrderCreatedResponse(NewOrderNo(now), fen, ToYuan(fen), fen * CpPerYuan / 100, "mock");
        await db.ExecuteAsync(
            """
            INSERT INTO nd_orders (order_no, user_id, amount_fen, cp, channel, status, created_at)
            VALUES (@OrderNo, @userId, @AmountFen, @Cp, @Channel, 'pending', @now)
            """,
            new { order.OrderNo, userId, order.AmountFen, order.Cp, order.Channel, now });
        return ApiResult.Ok(order);
    }

    private async Task<ApiResult> PayMockAsync(long userId, Payload p, long now)
    {
        if (!options.PayMockEnabled) return Fail(503, "演示支付已关闭");
        var orderNo = p.Text("orderNo", 40);
        return orderNo.Length == 0 ? Fail(400, "缺少订单号") : await PayAsync(userId, orderNo, "MOCK" + now, now);
    }

    /// <summary>
    /// 把一笔已确认收款的订单入账。订单行锁 + 状态检查保证并发或重试时只到账一次，
    /// 余额、订单状态、流水在同一个事务里提交。
    /// </summary>
    private Task<ApiResult> PayAsync(long userId, string orderNo, string tradeNo, long now) => db.InTransactionAsync(async (connection, transaction) =>
    {
        var order = await connection.QueryFirstOrDefaultAsync<OrderRow>(
            $"SELECT {OrderColumns} FROM nd_orders WHERE order_no = @orderNo FOR UPDATE", new { orderNo }, transaction);
        if (order is null || order.UserId != userId) return Fail(404, "订单不存在");

        const string readBalance = "SELECT cp_balance FROM nd_wallet WHERE user_id = @userId";
        if (order.Status == "paid")
        {
            var current = await connection.QueryFirstOrDefaultAsync<long?>(readBalance, new { userId }, transaction);
            return ApiResult.Ok(new PaymentResponse(true, current ?? order.Cp, order.Cp, Order.From(order)));
        }
        if (order.Status != "pending") return Fail(400, "订单状态不可支付：" + order.Status);

        var balance = await connection.QueryFirstOrDefaultAsync<long>(
            $"""
            {EnsureWallet};
            UPDATE nd_wallet SET cp_balance = cp_balance + @Cp, total_cny_fen = total_cny_fen + @AmountFen, updated_at = @now
             WHERE user_id = @userId;
            UPDATE nd_orders SET status = 'paid', trade_no = @tradeNo, paid_at = @now WHERE id = @Id;
            INSERT INTO nd_wallet_log (user_id, change_cp, balance_after, reason, order_no, remark, created_at)
            SELECT user_id, @Cp, cp_balance, 'recharge', @orderNo, '', @now FROM nd_wallet WHERE user_id = @userId;
            {readBalance}
            """,
            new { userId, now, tradeNo, orderNo, order.Id, order.Cp, order.AmountFen }, transaction);
        await transaction.CommitAsync();

        var paid = Order.From(order) with { Status = "paid", TradeNo = tradeNo, PaidAt = now };
        return ApiResult.Ok(new PaymentResponse(false, balance, order.Cp, paid));
    });

    /// <summary>金额优先取整数分 amountFen，否则按元 amountYuan 换算；超出单笔范围返回 null。</summary>
    internal static int? AmountFen(Payload p)
    {
        var fen = JsCoercion.Round(p.TextOrEmpty("amountFen", 32).Length > 0 ? p.Number("amountFen") : p.Number("amountYuan") * 100);
        return fen is >= MinFen and <= MaxFen ? (int)fen : null;
    }

    /// <summary>ND + 北京时间 yyyyMMddHHmmss + 8 位随机十六进制。</summary>
    internal static string NewOrderNo(long now) =>
        "ND" + DateTimeOffset.FromUnixTimeMilliseconds(now).ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMddHHmmss")
        + RandomNumberGenerator.GetHexString(8, lowercase: true);

    /// <summary>分 → 元，去掉多余的 0（30 而不是 30.00）。</summary>
    internal static decimal ToYuan(long fen) => fen % 100 == 0 ? fen / 100 : fen % 10 == 0 ? fen / 10 / 10m : fen / 100m;

    private static ApiResult Fail(int status, string message) => new(status, new RechargeError(message));
}
