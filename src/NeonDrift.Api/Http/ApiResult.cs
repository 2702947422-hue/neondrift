using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NeonDrift.Api.Features.Accounts;
using NeonDrift.Api.Features.Leaderboard;
using NeonDrift.Api.Features.Players;
using NeonDrift.Api.Features.Recharge;
using NeonDrift.Api.Features.Rooms;
using NeonDrift.Api.Features.Social;

namespace NeonDrift.Api.Http;

/// <summary>接口返回值：HTTP 状态码 + JSON 响应体。</summary>
public readonly record struct ApiResult(int Status, object Body)
{
    public static ApiResult Ok(object body) => new(200, body);

    public static ApiResult Error(int status, string message) => new(status, new ErrorResponse(message));

    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(Body, Body.GetType(), ApiJson.Default);
}

/// <summary>业务前置条件不满足时抛出，由入口统一转成响应。</summary>
public sealed class ApiException(int status, string message) : Exception(message)
{
    public ApiResult Result => ApiResult.Error(status, Message);
}

/// <param name="Ok">只有协议层错误会带 ok:false；业务错误沿用旧协议，只有 error 字段。</param>
public sealed record ErrorResponse(
    string Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Status = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Detail = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Ok = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Score>? Scores = null);

public sealed record OkResponse(bool Ok = true);

public sealed record HealthResponse(
    bool Ok,
    bool Db,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Ts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null);

/// <summary>把数据库里已经是 JSON 的片段原样写进响应，避免大存档反复解析。</summary>
public sealed record RawJson(string Text);

internal sealed class RawJsonConverter : JsonConverter<RawJson>
{
    public override RawJson Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, RawJson value, JsonSerializerOptions options) =>
        writer.WriteRawValue(value.Text, skipInputValidation: true);
}

[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(OkResponse))]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(LeaderboardResponse))]
[JsonSerializable(typeof(RoomResponse))]
[JsonSerializable(typeof(RoomListResponse))]
[JsonSerializable(typeof(LiveResponse))]
[JsonSerializable(typeof(SocialResponse))]
[JsonSerializable(typeof(FriendsResponse))]
[JsonSerializable(typeof(InviteSentResponse))]
[JsonSerializable(typeof(MessageSentResponse))]
[JsonSerializable(typeof(MessagesResponse))]
[JsonSerializable(typeof(PlayerBoundResponse))]
[JsonSerializable(typeof(AccountResponse))]
[JsonSerializable(typeof(WalletResponse))]
[JsonSerializable(typeof(OrderListResponse))]
[JsonSerializable(typeof(OrderCreatedResponse))]
[JsonSerializable(typeof(PaymentResponse))]
[JsonSerializable(typeof(RechargeError))]
internal sealed partial class ApiJsonContext : JsonSerializerContext;

internal static class ApiJson
{
    /// <summary>源生成元数据 + 不转义中文：响应体更小，也没有反射开销。</summary>
    public static readonly ApiJsonContext Default = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new RawJsonConverter() },
    });
}
