using System.Text.Json;
using System.Text.Json.Serialization;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Accounts;

internal sealed class UserRow
{
    public long Id { get; init; }
    public string Username { get; init; } = "";
    public string PassHash { get; init; } = "";
    public string SecAHash { get; init; } = "";
    public string? SaveData { get; init; }
    public long SaveTs { get; init; }
    /// <summary>仅按令牌查询时有值。</summary>
    public long ExpiresAt { get; init; }
}

public sealed record UserInfo(string Username);

/// <summary>云存档。keys 是客户端 localStorage 的快照，服务端不解释其内容。</summary>
public sealed record CloudSave(double Ts, RawJson Keys)
{
    private static readonly RawJson Empty = new("{}");

    internal static CloudSave? From(UserRow user)
    {
        if (string.IsNullOrEmpty(user.SaveData)) return null;
        try
        {
            using var document = JsonDocument.Parse(user.SaveData, new JsonDocumentOptions { MaxDepth = 512 });
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array) return new CloudSave(user.SaveTs, Empty);
            if (root.ValueKind != JsonValueKind.Object) return null;

            var data = new Payload(root);
            var ts = user.SaveTs != 0 ? user.SaveTs : data.Number("ts");
            return new CloudSave(double.IsFinite(ts) ? ts : 0, data.Truthy("keys") ? new RawJson(data["keys"].GetRawText()) : Empty);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed record AccountResponse
{
    public bool Ok { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Err { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Token { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Q { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public double? Ts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UserInfo? User { get; init; }

    [JsonIgnore] public bool IncludeSave { get; init; }
    [JsonIgnore] public CloudSave? CloudSave { get; init; }

    /// <summary>登录类接口即使没有存档也必须返回 "save": null，其它接口则不带这个字段。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RawJson? Save => IncludeSave
        ? new RawJson(CloudSave is null ? "null" : $"{{\"ts\":{JsCoercion.NumberToText(CloudSave.Ts)},\"keys\":{CloudSave.Keys.Text}}}")
        : null;
}
