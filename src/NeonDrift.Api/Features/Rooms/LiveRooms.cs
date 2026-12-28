using System.Collections.Concurrent;
using System.Text.Json;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Rooms;

/// <summary>
/// 房间里转瞬即逝的状态：比赛模式、是否准备、是否切到后台、人物形象、车的实时位置、道具事件、本局关门时刻。
/// 只放内存、不落库 —— 位置每秒上报好几次，写数据库既慢又没有保留价值；
/// 进程重启后，客户端下一次心跳就会把这些状态补回来。
/// </summary>
public sealed class LiveRooms
{
    private const long IdleMs = 10 * 60_000;

    private readonly ConcurrentDictionary<string, LiveRoom> _rooms = new(StringComparer.Ordinal);

    internal LiveRoom Get(string code) => _rooms.GetOrAdd(code, _ => new LiveRoom());

    internal LiveRoom? Find(string code) => _rooms.GetValueOrDefault(code);

    internal void Remove(string code) => _rooms.TryRemove(code, out _);

    public void RemoveIdle(long now)
    {
        foreach (var (code, room) in _rooms)
            if (room.TouchedAt < now - IdleMs) _rooms.TryRemove(code, out _);
    }
}

internal sealed class LivePlayer
{
    /// <summary>null = 旧版客户端，不会上报准备状态。</summary>
    public bool? Ready { get; set; }
    public bool Away { get; set; }
    /// <summary>正在用这个身份的页面；同一账号可能同时开在两台设备上。旧版客户端为空。</summary>
    public string Page { get; set; } = "";
    /// <summary>正在车库换车。</summary>
    public bool Busy { get; set; }
    /// <summary>人物形象代号（性别-套装，如 f-race），由客户端解释；旧版客户端为空。</summary>
    public string Look { get; set; } = "";
    /// <summary>车手头衔。</summary>
    public string Title { get; set; } = "";
    /// <summary>本局结束（冲线、超时或放弃）的时刻，0 表示还在跑。</summary>
    public long FinishedAt { get; set; }
    public long GaveUpAt { get; set; }
    public double[]? Pose { get; set; }
    public long PoseAt { get; set; }
    public double Progress { get; set; }
}

/// <summary>单个房间的内存状态；所有公开方法自带锁。</summary>
internal sealed class LiveRoom
{
    /// <summary>x, y, z, 车头朝向, x 方向速度, z 方向速度。</summary>
    public const int PoseLength = 6;
    private const long PoseTtlMs = 5_000;
    private const long KickMs = 10 * 60_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LivePlayer> _players = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _kicked = new(StringComparer.OrdinalIgnoreCase);
    private readonly ItemLog _items = new();
    private string? _mode;
    private long _raceId;

    /// <summary>比赛模式：普通、竞速或道具。</summary>
    public string Mode
    {
        get { lock (_gate) return _mode ?? RoomRules.NormalMode; }
        set { lock (_gate) _mode = RoomRules.ModeOf(value); }
    }

    /// <summary>服务重启后内存里没有模式了，用房主心跳带来的补上；已经有的不改。</summary>
    public void RestoreMode(string mode)
    {
        lock (_gate) _mode ??= RoomRules.ModeOf(mode);
    }

    public long TouchedAt { get; private set; }

    /// <summary>心跳里带的准备 / 后台 / 弃赛标记；没带的字段保持原值。</summary>
    public void Heartbeat(RoomRow room, string pid, bool? ready, bool away, bool gaveUp, long now)
    {
        lock (_gate)
        {
            TouchedAt = now;
            AlignRace(room);
            var player = PlayerOf(pid);
            player.Ready = ready ?? player.Ready;
            player.Away = away;
            if (gaveUp && player.GaveUpAt == 0) player.GaveUpAt = now;
        }
    }

    /// <summary>更新车手名片；look / title 为 null 表示这次没带，保持原值。</summary>
    public void UpdateProfile(string pid, string? look, string? title, bool busy)
    {
        lock (_gate)
        {
            var player = PlayerOf(pid);
            player.Look = look ?? player.Look;
            player.Title = title ?? player.Title;
            player.Busy = busy;
        }
    }

    /// <summary>进房：同一个车手开了两个页面时，以最后进来的为准。</summary>
    public void Enter(string pid, string page)
    {
        lock (_gate) PlayerOf(pid).Page = page;
    }

    /// <summary>这个车手已经在别的页面进了房，这一页该退出了；服务重启后先来的那页算数。</summary>
    public bool IsReplaced(string pid, string page)
    {
        lock (_gate)
        {
            if (page.Length == 0 || !_players.TryGetValue(pid, out var me)) return false;
            if (me.Page.Length == 0) me.Page = page;
            return me.Page != page;
        }
    }

    public void Kick(string pid, long now)
    {
        lock (_gate)
        {
            _players.Remove(pid);
            _kicked[pid] = now + KickMs;
        }
    }

    public bool IsKicked(string pid, long now)
    {
        lock (_gate) return _kicked.TryGetValue(pid, out var until) && now < until;
    }

    /// <summary>某位车手多久没心跳算离开：切到后台的（去聊天软件发房号）多留一会儿。</summary>
    public long TimeoutOf(string pid)
    {
        lock (_gate)
            return _players.TryGetValue(pid, out var p) && p.Away ? RoomRules.AwayTimeoutMs : RoomRules.LobbyTimeoutMs;
    }

    public LivePlayer Of(string pid)
    {
        lock (_gate) return PlayerOf(pid);
    }

    /// <summary>
    /// 上报自己的位置，换回其他人的最新位置。只有已在房间里的人（由数据库快照登记过）才能参与。
    /// </summary>
    public List<LivePose> Exchange(string pid, double[]? pose, long at, double progress, long now)
    {
        lock (_gate)
        {
            if (!_players.TryGetValue(pid, out var me)) return [];
            TouchedAt = now;
            // 网络乱序时，迟到的旧位置不能盖掉新的
            if (pose is not null && at > me.PoseAt) (me.Pose, me.PoseAt, me.Progress) = (pose, at, progress);

            var others = new List<LivePose>(_players.Count);
            foreach (var (id, p) in _players)
                if (p != me && p.Pose is not null && now - p.PoseAt < PoseTtlMs)
                    others.Add(new LivePose(id, p.PoseAt, p.Pose, p.Progress));
            return others;
        }
    }

    /// <summary>送上自己的道具事件，换回别人在 <paramref name="since"/> 之后的；不是正在跑的这一局就不收。</summary>
    public ItemExchange? ExchangeItems(string pid, long raceId, IEnumerable<ItemEvent> sent, long since, long now)
    {
        lock (_gate)
            return raceId != 0 && raceId == _raceId && _players.ContainsKey(pid) ? _items.Exchange(pid, sent, since, now) : null;
    }

    /// <summary>
    /// 用数据库里的名单校准内存，并判断本局进展。
    /// 关门时刻以服务器收到第一个冲线为准，所有人看到的倒计时一致。
    /// </summary>
    public RaceStatus Sync(RoomRow room, List<RoomPlayerRow> rows, long now)
    {
        lock (_gate)
        {
            TouchedAt = now;
            foreach (var gone in _players.Keys.Where(id => !rows.Exists(r => Same(r.Pid, id))).ToList()) _players.Remove(gone);
            foreach (var row in rows) PlayerOf(row.Pid);

            AlignRace(room);
            if (_raceId == 0) return default;

            long firstFinish = 0, lastDone = 0;
            var allDone = true;
            foreach (var row in rows)
            {
                if (row.Waiting) continue;
                var p = PlayerOf(row.Pid);
                if (row.Fin && p.FinishedAt == 0) p.FinishedAt = now;
                if (p.FinishedAt > 0) firstFinish = firstFinish == 0 ? p.FinishedAt : Math.Min(firstFinish, p.FinishedAt);

                var doneAt = p.FinishedAt > 0 ? p.FinishedAt : p.GaveUpAt;
                if (doneAt > 0) lastDone = Math.Max(lastDone, doneAt);
                else if (now - row.SeenAt < (p.Away ? RoomRules.AwayTimeoutMs : RoomRules.LobbyTimeoutMs)) allDone = false;
            }

            var closeAt = firstFinish > 0 ? firstFinish + RoomRules.CloseDelayMs : 0;
            var over = (allDone && now >= lastDone + RoomRules.ResultHoldMs)
                || (closeAt > 0 && now >= closeAt + RoomRules.ResultHoldMs);
            return new RaceStatus(closeAt, over);
        }
    }

    /// <summary>解析 [x, y, z, yaw, vx, vz]；格式不对或数值离谱时返回 null。</summary>
    public static double[]? ReadPose(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != PoseLength) return null;
        var pose = new double[PoseLength];
        var i = 0;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var n) || !(Math.Abs(n) < 1e5)) return null;
            pose[i++] = Math.Round(n, 3);
        }
        return pose;
    }

    /// <summary>换了一局（或回到大厅）就清掉上一局的位置、完赛记录和道具事件。</summary>
    private void AlignRace(RoomRow room)
    {
        var raceId = room.State == RoomRules.Race ? room.StartAt : 0;
        if (raceId == _raceId) return;
        _raceId = raceId;
        _items.Clear();
        foreach (var p in _players.Values)
            (p.FinishedAt, p.GaveUpAt, p.Pose, p.PoseAt, p.Progress) = (0, 0, null, 0, 0);
    }

    private LivePlayer PlayerOf(string pid)
    {
        if (!_players.TryGetValue(pid, out var p)) _players[pid] = p = new LivePlayer();
        return p;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <param name="CloseAt">关门时刻（服务器时间），还没人冲线时为 0。</param>
/// <param name="Over">本局已经结束，可以回到大厅等下一局。</param>
internal readonly record struct RaceStatus(long CloseAt, bool Over);
