using System.Collections.Frozen;
using System.Text.Json;
using MySqlConnector;
using NeonDrift.Api.Configuration;
using NeonDrift.Api.Data;
using NeonDrift.Api.Features.Accounts;
using NeonDrift.Api.Features.Leaderboard;
using NeonDrift.Api.Features.Players;
using NeonDrift.Api.Features.Recharge;
using NeonDrift.Api.Features.Rooms;
using NeonDrift.Api.Features.Social;

namespace NeonDrift.Api.Http;

public delegate Task<ApiResult> OperationHandler(Payload payload, long now);

/// <summary>
/// 唯一的 HTTP 入口。协议沿用旧版：任意路径 POST 一个 {"op": "..."}，按 op 分发；
/// 另有 GET /healthz 和 CORS 预检。
/// </summary>
public sealed class ApiEndpoint
{
    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 512 };

    private readonly FrozenDictionary<string, OperationHandler> _operations;
    private readonly LeaderboardService _leaderboard;
    private readonly AccountService _accounts;
    private readonly RechargeService _recharge;
    private readonly Database _db;
    private readonly ApiOptions _options;
    private readonly ILogger<ApiEndpoint> _logger;

    public ApiEndpoint(
        LeaderboardService leaderboard, RoomService rooms, SocialService social, MessageService messages,
        PlayerIdentityService identity, AccountService accounts, RechargeService recharge, Database db, ApiOptions options, ILogger<ApiEndpoint> logger)
    {
        (_leaderboard, _accounts, _recharge, _db, _options, _logger) = (leaderboard, accounts, recharge, db, options, logger);

        // 旧客户端同时存在 roomjoin / room_join 两种写法，查表前统一去掉下划线
        _operations = new Dictionary<string, OperationHandler>
        {
            ["submit"] = leaderboard.SubmitAsync,
            ["roomlist"] = rooms.ListAsync,      // 公共列表，谁都能看
            ["roomcreate"] = identity.RequireOrUnbound(rooms.CreateAsync),
            ["roomjoin"] = identity.RequireOrUnbound(rooms.JoinAsync),
            ["roompoll"] = identity.RequireOrUnbound(rooms.PollAsync),
            ["roomstart"] = identity.RequireOrUnbound(rooms.StartAsync),
            ["roomrematch"] = identity.RequireOrUnbound(rooms.RematchAsync),
            ["roomtrack"] = identity.RequireOrUnbound(rooms.ChangeTrackAsync),
            ["roomkick"] = identity.RequireOrUnbound(rooms.KickAsync),
            ["roomlive"] = identity.RequireOrUnbound(rooms.ExchangeLiveAsync),
            ["roomleave"] = identity.RequireOrUnbound(rooms.LeaveAsync),
            ["social"] = identity.RequireOrUnbound(social.SyncAsync),
            ["friendadd"] = identity.RequireOrUnbound(social.AddFriendAsync),
            ["frienddel"] = identity.RequireOrUnbound(social.RemoveFriendAsync),
            ["invite"] = identity.RequireOrUnbound(social.InviteAsync),
            ["inviteack"] = identity.RequireOrUnbound(social.AcknowledgeInvitesAsync),
            ["pidclaim"] = identity.ClaimAsync,
            ["pidbind"] = identity.BindAsync,
            ["pidmerge"] = identity.MergeFriendsAsync,
            ["dmsend"] = identity.Require(messages.SendAsync),
            ["dmpoll"] = identity.Require(messages.PollAsync),
            ["dmread"] = identity.Require(messages.MarkReadAsync),
        }.ToFrozenDictionary();
    }

    public async Task HandleAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.AccessControlAllowOrigin = _options.CorsOrigin;
        headers.AccessControlAllowMethods = "GET,POST,OPTIONS";
        headers.AccessControlAllowHeaders = "Content-Type,Prefer,X-Requested-With";
        headers.AccessControlMaxAge = "86400";

        var request = context.Request;
        if (HttpMethods.IsOptions(request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        ApiResult result;
        if (HttpMethods.IsPost(request.Method))
        {
            headers.CacheControl = "no-store";
            result = await PostAsync(request);
        }
        else if (HttpMethods.IsGet(request.Method) && !request.QueryString.HasValue
            && request.Path.Value is "/healthz" or "/lbapi/healthz")
        {
            result = await HealthAsync();
        }
        else
        {
            result = new ApiResult(404, new ErrorResponse("not found", Ok: false));
        }

        var body = result.ToJson();
        context.Response.StatusCode = result.Status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body);
    }

    private async Task<ApiResult> PostAsync(HttpRequest request)
    {
        JsonDocument? document = null;
        try
        {
            document = await ReadBodyAsync(request);
            return await DispatchAsync(new Payload(document?.RootElement ?? default), TimeProvider.System.GetUtcNow().ToUnixTimeMilliseconds());
        }
        catch (ApiException e)
        {
            return e.Result;
        }
        catch (BadHttpRequestException e)
        {
            return new ApiResult(e.StatusCode, new ErrorResponse(e.StatusCode == 413 ? "请求体过大" : "bad request", Ok: false));
        }
        catch (Exception e)
        {
            _logger.LogError(e, "请求处理失败");
            return new ApiResult(500, new ErrorResponse("internal", Detail: Database.Describe(e)));
        }
        finally
        {
            document?.Dispose();
        }
    }

    /// <summary>空请求体或非法 JSON 按空对象处理（等价于读默认榜单），与旧版一致。</summary>
    private static async Task<JsonDocument?> ReadBodyAsync(HttpRequest request)
    {
        try { return await JsonDocument.ParseAsync(request.Body, ParseOptions); }
        catch (JsonException) { return null; }
    }

    private async Task<ApiResult> DispatchAsync(Payload payload, long now)
    {
        var op = payload.Truthy("op")
            ? JsCoercion.ToText(payload["op"]).ToLowerInvariant()
            : payload.Has("total") ? "submit" : "list";

        if (op.StartsWith("auth", StringComparison.Ordinal))
            return await _accounts.HandleAsync(op, payload, now);
        if (op.StartsWith("recharge", StringComparison.Ordinal))
            return await _recharge.HandleAsync(op, payload, now);

        if (!_operations.TryGetValue(op.Replace("_", ""), out var handler))
            return await _leaderboard.ListAsync(payload, now); // 未知 op 一律当读榜

        try
        {
            return await handler(payload, now);
        }
        catch (MySqlException e)
        {
            _logger.LogError(e, "数据库操作失败 op={Op}", op);
            return new ApiResult(502, new ErrorResponse("db operation failed", 502, Database.Describe(e)));
        }
    }

    private async Task<ApiResult> HealthAsync()
    {
        try
        {
            await _db.PingAsync();
            return ApiResult.Ok(new HealthResponse(true, true, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }
        catch (Exception e)
        {
            return new ApiResult(503, new HealthResponse(false, false, Error: Database.Describe(e, 120)));
        }
    }
}
