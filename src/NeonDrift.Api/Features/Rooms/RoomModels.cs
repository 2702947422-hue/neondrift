using System.Text.Json.Serialization;

namespace NeonDrift.Api.Features.Rooms;

public static class RoomRules
{
    public const int MaxPlayers = 5;
    public const int CodeLength = 5;
    /// <summary>大厅里超过 25 秒没心跳视为离开。</summary>
    public const long LobbyTimeoutMs = 25_000;
    /// <summary>公共列表里 60 秒内有心跳的车手才算在房间。</summary>
    public const long ListedTimeoutMs = 60_000;
    /// <summary>9 秒内有心跳显示为在线。</summary>
    public const long OnlineWindowMs = 9_000;
    /// <summary>房主点开始后留给各端同步倒计时的时间。</summary>
    public const long StartDelayMs = 4_300;
    public const long RoomLifetimeMs = 3 * 3_600_000L;

    public const string Lobby = "lobby";
    public const string Race = "race";
}

internal sealed class RoomRow
{
    public string Id { get; init; } = "";
    public string Track { get; init; } = "";
    public int Laps { get; init; }
    public string State { get; init; } = "";
    public string Host { get; set; } = "";
    public long StartAt { get; init; }
}

internal sealed class RoomPlayerRow
{
    public string Pid { get; init; } = "";
    public string Name { get; init; } = "";
    public string Model { get; init; } = "";
    public string Color { get; init; } = "";
    public int Lap { get; init; }
    public double Prog { get; init; }
    public long TMs { get; init; }
    public bool Fin { get; init; }
    public long SeenAt { get; init; }
}

internal sealed class ListedPlayerRow
{
    public string Id { get; init; } = "";
    public string Track { get; init; } = "";
    public int Laps { get; init; }
    public string Host { get; init; } = "";
    public string Pid { get; init; } = "";
    public string Name { get; init; } = "";
    public long SeenAt { get; init; }
}

public sealed record RoomInfo(
    string Code, string Track, int Laps, string State, string Host,
    [property: JsonPropertyName("start_at")] long StartAt,
    bool Full);

public sealed record RoomPlayer(
    string Pid, string Name, string Model, string Color, int Lap, double Prog, long T, bool Fin, bool Online, int Rank);

/// <summary>房间快照响应；离房 / 关房时部分字段为空并省略。</summary>
public sealed record RoomResponse
{
    public bool Ok { get; init; } = true;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Closed { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Left { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Now { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Me { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public RoomInfo? Room { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<RoomPlayer>? Players { get; init; }
}

public sealed record ListedRoom(
    string Code, string Track, int Laps, string Host, int Players, int Cap, bool Full, bool Mine,
    IReadOnlyList<string> Names, long Ttl);

public sealed record RoomListResponse(bool Ok, IReadOnlyList<ListedRoom> Rooms, long Now);
