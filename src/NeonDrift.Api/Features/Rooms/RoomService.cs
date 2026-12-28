using System.Security.Cryptography;
using Dapper;
using MySqlConnector;
using NeonDrift.Api.Data;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Rooms;

/// <summary>线上对战房间：开房、加入、心跳同步、开赛、踢人、离房。</summary>
public sealed class RoomService(Database db, LiveRooms live)
{
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // 去掉易混淆的 I/O/0/1

    private const string SelectRoom =
        """

        SELECT id, track, laps, state, host, start_at FROM lb_rooms WHERE id = @code;
        SELECT pid, name, model, color, lap, prog, t_ms, fin, seen_at
          FROM lb_room_players WHERE room = @code ORDER BY id;
        """;

    private const string UpsertPlayer =
        """

        INSERT INTO lb_room_players (room, pid, name, model, color, lap, prog, t_ms, fin, seen_at)
        VALUES (@code, @pid, @name, @model, @color, @lap, @prog, @tMs, @fin, @now)
            ON DUPLICATE KEY UPDATE name = VALUES(name), model = VALUES(model), color = VALUES(color),
               lap = VALUES(lap), prog = VALUES(prog), t_ms = VALUES(t_ms), fin = VALUES(fin), seen_at = VALUES(seen_at);
        """;

    private const string TouchPlayer =
        """
        UPDATE lb_room_players
           SET seen_at = @now, name = COALESCE(@name, name), model = COALESCE(@model, model), color = COALESCE(@color, color)
         WHERE room = @code AND pid = @pid;
        """;

    private const string ResetPlayers =
        """

        UPDATE lb_room_players SET lap = 1, prog = 0, t_ms = 0, fin = 0 WHERE room = @code;
        """;

    // 上一局的完赛标记可能在下一局开始后才送到：只认比赛中的房间，新客户端还会核对是哪一局。
    // 冲线后成绩就定了，之后再报什么都不改
    private const string UpdateProgress =
        """

        UPDATE lb_room_players
           SET lap = COALESCE(@lap, lap), prog = COALESCE(@prog, prog), t_ms = COALESCE(@tMs, t_ms), fin = COALESCE(@fin, fin)
         WHERE room = @code AND pid = @pid AND lap > 0 AND fin = 0
           AND EXISTS (SELECT 1 FROM lb_rooms WHERE id = @code AND state = 'race'
                          AND start_at <= @now AND (@race = 0 OR start_at = @race));
        """;

    // 多个心跳可能同时发现本局结束，条件更新保证只回大厅一次
    private const string BackToLobby =
        """
        UPDATE lb_rooms SET state = 'lobby', start_at = 0, updated_at = @now
         WHERE id = @code AND state = 'race' AND start_at = @startAt;
        UPDATE lb_room_players SET lap = 1, prog = 0, t_ms = 0, fin = 0
         WHERE room = @code AND EXISTS (SELECT 1 FROM lb_rooms WHERE id = @code AND state = 'lobby');
        """;

    // 只删确实没人的房间：判定空房和删除之间可能刚好有人重连
    private const string DeleteRoomIfEmpty =
        """

        DELETE FROM lb_rooms WHERE id = @code
           AND NOT EXISTS (SELECT 1 FROM lb_room_players WHERE room = @code);
        """;

    private sealed record RoomState(RoomRow? Room, List<RoomPlayerRow> Players);

    public async Task<ApiResult> CreateAsync(Payload p, long now)
    {
        var pid = p.PlayerId();
        if (pid.Length == 0) return ApiResult.Error(400, "pid required");

        var track = TrackOf(p);
        var laps = p.ClampInt("laps", 1, 5, 3);
        var name = p.PlayerName();

        for (var attempt = 0; attempt < 6; attempt++)
        {
            var code = RandomNumberGenerator.GetString(CodeAlphabet, RoomRules.CodeLength);
            try
            {
                var state = await QueryRoomAsync(
                    """
                    INSERT INTO lb_rooms (id, track, laps, state, host, start_at, created_at, updated_at)
                    VALUES (@code, @track, @laps, 'lobby', @pid, 0, @now, @now);
                    """ + UpsertPlayer + SelectRoom,
                    new
                    {
                        code, track, laps, pid, name, now,
                        model = p.Text("model", 8), color = p.Text("color", 16),
                        lap = 1, prog = 0d, tMs = 0L, fin = false,
                    });
                live.Get(code).Mode = p.Text("mode", 8);
                live.Get(code).Enter(pid, PageOf(p));
                UpdateProfile(code, pid, p);
                return await SnapshotAsync(code, pid, now, state);
            }
            catch (MySqlException e) when (Database.IsDuplicateKey(e))
            {
                // 房号撞了，换一个再试
            }
        }
        return ApiResult.Error(503, "房号用完了，再试一次");
    }

    /// <summary>公共房间列表：大厅状态且还有活人的房间。</summary>
    public async Task<ApiResult> ListAsync(Payload p, long now)
    {
        var pid = p.PlayerId();
        var limit = p.ClampInt("limit", 1, 24, 12);

        var rows = await db.QueryAsync<ListedPlayerRow>(
            """
            SELECT r.id, r.track, r.laps, r.host, p.pid, p.name, p.seen_at
              FROM (SELECT id, track, laps, host FROM lb_rooms
                     WHERE state = 'lobby' ORDER BY updated_at DESC LIMIT 80) r
              JOIN lb_room_players p ON p.room = r.id
             WHERE p.seen_at > @aliveAfter
             ORDER BY p.id
            """,
            new { aliveAfter = now - RoomRules.ListedTimeoutMs });

        var rooms = rows
            .GroupBy(r => r.Id)
            .Select(group =>
            {
                var room = group.First();
                var names = group.OrderByDescending(r => r.Pid == room.Host).Select(r => NameOf(r.Name)).ToList();
                return new ListedRoom(
                    Code: room.Id,
                    Track: room.Track is { Length: > 0 } t ? t : Defaults.Track,
                    Laps: room.Laps == 0 ? 3 : room.Laps,
                    Host: names[0],
                    Players: names.Count,
                    Cap: RoomRules.MaxPlayers,
                    Full: names.Count >= RoomRules.MaxPlayers,
                    Mine: pid.Length > 0 && group.Any(r => r.Pid == pid),
                    Names: names.Take(5).ToList(),
                    Ttl: Math.Max(0, RoomRules.ListedTimeoutMs - (now - group.Max(r => r.SeenAt))),
                    Mode: live.Find(room.Id)?.Mode ?? RoomRules.NormalMode);
            })
            .OrderByDescending(r => r.Players)
            .ThenBy(r => r.Code, StringComparer.Ordinal)
            .Take(limit)
            .ToList();

        return ApiResult.Ok(new RoomListResponse(true, rooms, now));
    }

    public async Task<ApiResult> JoinAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        if (pid.Length == 0) return ApiResult.Error(400, "pid required");
        if (code.Length == 0) return ApiResult.Error(400, "房号不能为空");
        if (live.Find(code) is { } known && known.IsKicked(pid, now)) return Kicked();

        var state = await QueryRoomAsync(SelectRoom, new { code });
        if (state.Room is null) return ApiResult.Error(404, "房间不存在，检查一下房号");
        var racing = state.Room.State != RoomRules.Lobby;
        var seated = Contains(state.Players, pid);
        // 新客户端带 wait 表示愿意进房等下一局；旧客户端一进来就会直接发车，只能拒绝
        if (racing && !p.Truthy("wait")) return ApiResult.Error(409, "这局已经开始了，等下一局");
        if (!seated && state.Players.Count >= RoomRules.MaxPlayers) return RoomFull();

        // 比赛中断线重进的人保留原来的进度，只刷新心跳
        state = racing && seated
            ? await QueryRoomAsync(TouchPlayer + SelectRoom, new { code, pid, now, name = p.PlayerName(), model = (string?)null, color = (string?)null })
            : await QueryRoomAsync(UpsertPlayer + SelectRoom, new
            {
                code, pid, now,
                name = p.PlayerName(), model = p.Text("model", 8), color = p.Text("color", 16),
                lap = racing ? 0 : 1, prog = 0d, tMs = 0L, fin = false,
            });
        if (state.Room is { } room)
        {
            live.Get(code).Heartbeat(room, pid, ReadyOf(p), away: false, gaveUp: false, now);
            live.Get(code).Enter(pid, PageOf(p));
            UpdateProfile(code, pid, p);
        }
        return await SnapshotOrClosedAsync(code, pid, now, state);
    }

    /// <summary>
    /// 心跳 + 进度上报，每位玩家每秒约 1 次：正常情况下更新和读取快照合在一次数据库往返里完成。
    /// 更高频的位置同步走 <see cref="ExchangeLiveAsync"/>，不碰数据库。
    /// </summary>
    public async Task<ApiResult> PollAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        if (pid.Length == 0 || code.Length == 0) return ApiResult.Error(400, "code/pid required");
        if (live.Find(code) is { } known)
        {
            if (known.IsKicked(pid, now)) return Kicked();
            if (known.IsReplaced(pid, PageOf(p))) return ApiResult.Error(403, "你在另一个页面或设备上进了这间房");
        }

        // null = 本次没带这个字段，保留原值
        var name = p.Truthy("name") ? p.PlayerName() : null;
        var model = p.Has("model") ? p.TextOrEmpty("model", 8) : null;
        var color = p.Has("color") ? p.TextOrEmpty("color", 16) : null;
        int? lap = p.Has("lap") ? p.ClampInt("lap", 1, 9, 1) : null;
        double? prog = p.Has("prog") ? p.Clamp("prog", 0, 9, 0) : null;
        long? tMs = p.Has("t_ms") ? p.ClampInt("t_ms", 0, 86_400_000, 0) : null;
        bool? fin = p.Has("fin") ? p.Truthy("fin") : null;

        var race = (long)p.Clamp("race", 0, long.MaxValue / 2, 0);
        var hasProgress = lap is not null || prog is not null || tMs is not null || fin is not null;

        var state = await QueryRoomAsync(
            TouchPlayer + (hasProgress ? UpdateProgress : "") + SelectRoom,
            new { code, pid, now, name, model, color, lap, prog, tMs, fin, race });

        if (state.Room is null) return RoomClosed();
        if (!Contains(state.Players, pid))
        {
            // 行不在了（被清理或首次重连）：大厅里可以重新入座，比赛中只能等下一局
            var racing = state.Room.State != RoomRules.Lobby;
            if (racing && !p.Truthy("wait")) return ApiResult.Error(404, "房间已开局");
            if (state.Players.Count >= RoomRules.MaxPlayers) return RoomFull();

            state = await QueryRoomAsync(UpsertPlayer + SelectRoom, new
            {
                code, pid, now,
                name = name ?? Defaults.PlayerName, model = model ?? "", color = color ?? "",
                lap = racing ? 0 : 1, prog = 0d, tMs = 0L, fin = false,
            });
        }
        if (state.Room is { } room)
        {
            var gaveUp = p.Truthy("out") && (race == 0 || race == room.StartAt);
            live.Get(code).Heartbeat(room, pid, ReadyOf(p), p.Truthy("away"), gaveUp, now);
            if (p.Has("mode") && SamePid(room.Host, pid)) live.Get(code).RestoreMode(p.Text("mode", 8));
            UpdateProfile(code, pid, p);
        }
        return await SnapshotOrClosedAsync(code, pid, now, state);
    }

    /// <summary>
    /// 交换实时位置和道具事件，每位玩家每秒约 8 次。只读写内存，数据库压力为零；
    /// 房间或人不在内存里（刚重启、还没心跳过）就返回空列表，下一次心跳会补上。
    /// </summary>
    public Task<ApiResult> ExchangeLiveAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        if (pid.Length == 0 || code.Length == 0) return Task.FromResult(ApiResult.Error(400, "code/pid required"));

        // 采样时刻由客户端换算成服务器时间后带上来，只允许落在最近一小段里
        var at = (long)p.Clamp("at", now - 1_500, now, now);
        var room = live.Find(code);
        if (room?.IsReplaced(pid, PageOf(p)) == true) room = null;
        IReadOnlyList<LivePose> others = room?.Exchange(
            pid, LiveRoom.ReadPose(p["p"]), at, p.Clamp("prog", 0, 9, 0), now) ?? [];
        // 道具赛才带 race：核对是哪一局，上一局迟到的事件不会串到这一局
        var items = p.Has("race")
            ? room?.ExchangeItems(pid, (long)p.Clamp("race", 0, long.MaxValue / 2, 0), ItemLog.Read(p["ev"]),
                (long)p.Clamp("since", 0, long.MaxValue / 2, 0), now)
            : null;
        return Task.FromResult(ApiResult.Ok(new LiveResponse(true, now, others, items?.Ack, items?.Events)));
    }

    public async Task<ApiResult> StartAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        var state = await QueryAsHostAsync(code, pid, "只有房主可以开始对战");
        if (state.Room!.State == RoomRules.Race) return await SnapshotAsync(code, pid, now, state);
        if (state.Players.Count == 0) return ApiResult.Error(400, "房间里还没有人");

        // 全员准备才能发车；已经掉线、只是还没被清掉的人不算
        var seats = live.Get(code);
        var notReady = state.Players.Count(x =>
            !SamePid(x.Pid, pid) && now - x.SeenAt < seats.TimeoutOf(x.Pid) && seats.Of(x.Pid).Ready == false);
        if (notReady > 0) return ApiResult.Error(409, $"还有 {notReady} 位车手没准备");

        state = await QueryRoomAsync(
            "UPDATE lb_rooms SET state = 'race', start_at = @startAt, updated_at = @now WHERE id = @code;" + ResetPlayers + SelectRoom,
            new { code, now, startAt = now + RoomRules.StartDelayMs });
        return await SnapshotAsync(code, pid, now, state);
    }

    public async Task<ApiResult> RematchAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        await QueryAsHostAsync(code, pid, "只有房主可以开启新一局");

        var state = await QueryRoomAsync(
            "UPDATE lb_rooms SET state = 'lobby', start_at = 0, updated_at = @now WHERE id = @code;" + ResetPlayers + SelectRoom,
            new { code, now });
        return await SnapshotAsync(code, pid, now, state);
    }

    /// <summary>房主改赛道 / 圈数 / 模式；没带的那项保持不变。</summary>
    public async Task<ApiResult> ChangeTrackAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        var state = await QueryAsHostAsync(code, pid, "只有房主可以换赛道");
        if (state.Room!.State != RoomRules.Lobby) return ApiResult.Error(409, "已经开始，不能换赛道");

        if (p.Has("mode")) live.Get(code).Mode = p.Text("mode", 8);
        state = await QueryRoomAsync(
            "UPDATE lb_rooms SET track = COALESCE(@track, track), laps = COALESCE(@laps, laps), updated_at = @now WHERE id = @code;" + SelectRoom,
            new
            {
                code, now,
                track = p.Has("track") || !(p.Has("laps") || p.Has("mode")) ? TrackOf(p) : null,
                laps = p.Has("laps") ? p.ClampInt("laps", 1, 5, 3) : (int?)null,
            });
        return await SnapshotAsync(code, pid, now, state);
    }

    public async Task<ApiResult> KickAsync(Payload p, long now)
    {
        var (pid, code, target) = (p.PlayerId(), p.RoomCode(), p.Text("target", 40));
        await QueryAsHostAsync(code, pid, "只有房主可以请人离开");
        if (target.Length == 0 || SamePid(target, pid)) return ApiResult.Error(400, "没有选择要请出的车手");

        var state = await QueryRoomAsync(
            "DELETE FROM lb_room_players WHERE room = @code AND pid = @target;" + SelectRoom, new { code, target });
        live.Get(code).Kick(target, now);
        return await SnapshotAsync(code, pid, now, state);
    }

    public async Task<ApiResult> LeaveAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        if (code.Length == 0 || pid.Length == 0) return ApiResult.Error(400, "code/pid required");
        // 座位已经归另一个页面了，不能把它也请出去
        if (live.Find(code)?.IsReplaced(pid, PageOf(p)) == true) return ApiResult.Ok(new RoomResponse { Left = true });

        var state = await QueryRoomAsync(
            "DELETE FROM lb_room_players WHERE room = @code AND pid = @pid;" + SelectRoom, new { code, pid });
        if (state.Players.Count == 0)
        {
            if (state.Room is not null) await db.ExecuteAsync(DeleteRoomIfEmpty, new { code });
            live.Remove(code);
            return ApiResult.Ok(new RoomResponse { Closed = true });
        }

        if (state.Room is { } room && room.Host == pid) await HandOverHostAsync(room, NextHost(state.Players, now), now);
        var snapshot = await BuildSnapshotAsync(code, pid, now, state);
        return ApiResult.Ok((snapshot ?? new RoomResponse()) with { Left = true });
    }

    // ---------------------------------------------------------------- 快照

    private async Task<ApiResult> SnapshotAsync(string code, string pid, long now, RoomState state) =>
        ApiResult.Ok(await BuildSnapshotAsync(code, pid, now, state) ?? new RoomResponse());

    private async Task<ApiResult> SnapshotOrClosedAsync(string code, string pid, long now, RoomState state) =>
        await BuildSnapshotAsync(code, pid, now, state) is { } snapshot ? ApiResult.Ok(snapshot) : RoomClosed();

    /// <summary>
    /// 组装房间快照，并顺带推进房间状态：本局跑完自动回大厅、大厅里清掉掉线的人、房主不在就换人。
    /// 人走光则关房并返回 null。
    /// </summary>
    private async Task<RoomResponse?> BuildSnapshotAsync(string code, string pid, long now, RoomState state)
    {
        if (state.Room is null) return null;

        var room = live.Get(code);
        var status = room.Sync(state.Room, state.Players, now);
        if (status.Over)
        {
            state = await QueryRoomAsync(BackToLobby + SelectRoom, new { code, now, startAt = state.Room.StartAt });
            if (state.Room is null) return null;
            status = room.Sync(state.Room, state.Players, now);
        }

        var players = state.Players;
        bool Alive(RoomPlayerRow x) => now - x.SeenAt < room.TimeoutOf(x.Pid);
        if (state.Room.State == RoomRules.Lobby)
        {
            var gone = players.Where(x => !Alive(x)).Select(x => x.Pid).ToList();
            if (gone.Count > 0)
            {
                // 带上 seen_at 条件：判定掉线和删除之间可能刚好有人重连
                const string evict = "DELETE FROM lb_room_players WHERE room = @code AND pid IN @gone AND seen_at < @aliveAfter;";
                var args = new { code, gone, aliveAfter = now - RoomRules.LobbyTimeoutMs };
                players.RemoveAll(x => gone.Contains(x.Pid));
                await db.ExecuteAsync(players.Count == 0 ? evict + DeleteRoomIfEmpty : evict, args);
                if (players.Count == 0)
                {
                    live.Remove(code);
                    return null;
                }
            }
        }
        // 比赛中不删人（还能断线重连），但房主掉线要换人，否则没人能开下一局
        if (!players.Exists(x => SamePid(x.Pid, state.Room.Host) && Alive(x)) && players.Exists(Alive))
            await HandOverHostAsync(state.Room, NextHost(players.FindAll(Alive), now), now);

        var racing = state.Room.State == RoomRules.Race;
        var slots = players.Select((x, i) => (x.Pid, i)).ToDictionary(x => x.Pid, x => x.i, StringComparer.OrdinalIgnoreCase);
        return new RoomResponse
        {
            Now = now,
            Me = pid,
            Room = new RoomInfo(
                state.Room.Id,
                state.Room.Track is { Length: > 0 } t ? t : Defaults.Track,
                state.Room.Laps == 0 ? 3 : state.Room.Laps,
                state.Room.State is { Length: > 0 } s ? s : RoomRules.Lobby,
                state.Room.Host,
                state.Room.StartAt,
                players.Count >= RoomRules.MaxPlayers,
                status.CloseAt,
                room.Mode),
            // 大厅按进房先后排，比赛中按名次排
            Players = (racing ? players.Order(RaceOrder.Instance) : players.AsEnumerable())
                .Select((x, i) =>
                {
                    var p = room.Of(x.Pid);
                    return new RoomPlayer(
                        x.Pid, NameOf(x.Name), x.Model, x.Color, x.Waiting ? 1 : x.Lap, x.Prog, x.TMs, x.Fin,
                        now - x.SeenAt < RoomRules.OnlineWindowMs, i + 1,
                        slots[x.Pid], p.Ready ?? true, p.Away, racing && x.Waiting, racing && p.GaveUpAt > 0,
                        p.Busy, p.Look, p.Title);
                })
                .ToList(),
        };
    }

    private void UpdateProfile(string code, string pid, Payload p) => live.Get(code).UpdateProfile(
        pid,
        p.Has("look") ? p.TextOrEmpty("look", 16) : null,
        p.Has("title") ? p.TextOrEmpty("title", 24) : null,
        p.Truthy("busy"));

    /// <summary>下一任房主：优先进房最早且此刻在线的人。</summary>
    private static string NextHost(List<RoomPlayerRow> players, long now) =>
        (players.Find(x => now - x.SeenAt < RoomRules.OnlineWindowMs) ?? players[0]).Pid;

    private async Task HandOverHostAsync(RoomRow room, string host, long now)
    {
        await db.ExecuteAsync("UPDATE lb_rooms SET host = @host, updated_at = @now WHERE id = @code", new { code = room.Id, host, now });
        room.Host = host;
    }

    private Task<RoomState> QueryRoomAsync(string sql, object args) =>
        db.QueryMultipleAsync(sql, args, async grid => new RoomState(
            await grid.ReadFirstOrDefaultAsync<RoomRow>(),
            (await grid.ReadAsync<RoomPlayerRow>()).AsList()));

    private async Task<RoomState> QueryAsHostAsync(string code, string pid, string forbidden)
    {
        var state = await QueryRoomAsync(SelectRoom, new { code });
        if (state.Room is null) throw new ApiException(404, "房间不存在");
        if (state.Room.Host != pid) throw new ApiException(403, forbidden);
        return state;
    }

    // pid 列是大小写不敏感的唯一键，判断“是否已在房间”要和数据库口径一致
    private static bool Contains(List<RoomPlayerRow> players, string pid) => players.Exists(x => SamePid(x.Pid, pid));

    private static bool SamePid(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // null = 旧版客户端没有准备状态，按已准备处理
    private static bool? ReadyOf(Payload p) => p.Has("ready") ? p.Truthy("ready") : null;

    /// <summary>页面编号，每次打开网页随机生成。</summary>
    private static string PageOf(Payload p) => p.Text("page", 24);

    private static string NameOf(string name) => name.Length > 0 ? name : Defaults.PlayerName;

    private static string TrackOf(Payload p) => p.Text("track", 24, Defaults.Track) is { Length: > 0 } t ? t : Defaults.Track;

    private static ApiResult RoomFull() => ApiResult.Error(409, "房间满了（最多 5 人）");

    private static ApiResult Kicked() => ApiResult.Error(403, "你被房主请出了这个房间");

    private static ApiResult RoomClosed() => ApiResult.Error(404, "房间已关闭");
}
