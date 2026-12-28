using System.Text.Json.Serialization;

namespace NeonDrift.Api.Features.Rooms;

public static class RoomRules
{
    public const int MaxPlayers = 5;
    public const int CodeLength = 5;
    /// <summary>大厅里超过 25 秒没心跳视为离开。</summary>
    public const long LobbyTimeoutMs = 25_000;
    /// <summary>切到后台的车手（多半是去发房号）保留 3 分钟座位。</summary>
    public const long AwayTimeoutMs = 180_000;
    /// <summary>公共列表里 60 秒内有心跳的车手才算在房间。</summary>
    public const long ListedTimeoutMs = 60_000;
    /// <summary>9 秒内有心跳显示为在线。</summary>
    public const long OnlineWindowMs = 9_000;
    /// <summary>房主点开始后留给各端同步倒计时的时间。</summary>
    public const long StartDelayMs = 5_000;
    /// <summary>第一名冲线后，其他人还有多久可以跑完。</summary>
    public const long CloseDelayMs = 10_000;
    /// <summary>一局结束后留出一点时间让所有人拿到最终成绩，再回到大厅。</summary>
    public const long ResultHoldMs = 3_500;
    /// <summary>这么久没有任何人心跳的房间直接清理。</summary>
    public const long AbandonedMs = 10 * 60_000L;
    public const long RoomLifetimeMs = 3 * 3_600_000L;

    public const string Lobby = "lobby";
    public const string Race = "race";

    public const string NormalMode = "normal";
    public const string SpeedMode = "speed";
    public const string ItemMode = "item";

    /// <summary>不认识的模式一律当普通模式。</summary>
    public static string ModeOf(string? mode) => mode is SpeedMode or ItemMode ? mode : NormalMode;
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

    /// <summary>开赛后才进房、等下一局的人，用 lap = 0 标记。</summary>
    public bool Waiting => Lap == 0;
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
    bool Full,
    [property: JsonPropertyName("close_at")] long CloseAt,
    string Mode);

/// <param name="Slot">进房先后，用来排发车位。</param>
/// <param name="Wait">开赛后才进来，等下一局。</param>
/// <param name="Out">放弃了本局。</param>
/// <param name="Busy">正在车库换车。</param>
/// <param name="Look">人物形象代号；旧版客户端为空。</param>
/// <param name="Title">车手头衔。</param>
public sealed record RoomPlayer(
    string Pid, string Name, string Model, string Color, int Lap, double Prog, long T, bool Fin, bool Online, int Rank,
    int Slot, bool Ready, bool Away, bool Wait, bool Out,
    bool Busy, string Look, string Title);

/// <param name="At">采样时刻（服务器时间）。</param>
/// <param name="P">x, y, z, 朝向, x 方向速度, z 方向速度。</param>
public sealed record LivePose(string Pid, long At, double[] P, double Prog);

/// <param name="Ack">道具事件送达到第几条；这次没有交换道具事件时省略。</param>
/// <param name="Events">别人的道具事件。</param>
public sealed record LiveResponse(
    bool Ok, long Now, IReadOnlyList<LivePose> Players,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Ack = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ItemEvent>? Events = null);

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
    IReadOnlyList<string> Names, long Ttl, string Mode);

public sealed record RoomListResponse(bool Ok, IReadOnlyList<ListedRoom> Rooms, long Now);
