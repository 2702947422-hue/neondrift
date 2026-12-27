using System.Security.Cryptography;
using Dapper;
using MySqlConnector;
using NeonDrift.Api.Data;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Rooms;

/// <summary>线上对战房间：开房、加入、心跳同步、开赛、离房。</summary>
public sealed class RoomService(Database db)
{
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // 去掉易混淆的 I/O/0/1

    private const string SelectRoom =
        """

        SELECT id, track, laps, state, host, start_at FROM lb_rooms WHERE id = @code;
        SELECT pid, name, model, color, lap, prog, t_ms, fin, seen_at
          FROM lb_room_players WHERE room = @code ORDER BY seen_at, id;
        """;

    private const string UpsertPlayer =
        """

        INSERT INTO lb_room_players (room, pid, name, model, color, lap, prog, t_ms, fin, seen_at)
        VALUES (@code, @pid, @name, @model, @color, @lap, @prog, @tMs, @fin, @now)
            ON DUPLICATE KEY UPDATE name = VALUES(name), model = VALUES(model), color = VALUES(color),
               lap = VALUES(lap), prog = VALUES(prog), t_ms = VALUES(t_ms), fin = VALUES(fin), seen_at = VALUES(seen_at);
        """;

    private const string ResetPlayers =
        """

        UPDATE lb_room_players SET lap = 1, prog = 0, t_ms = 0, fin = 0, seen_at = @now WHERE room = @code;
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
                        model = p.Text("model", 4), color = p.Text("color", 16),
                        lap = 1, prog = 0d, tMs = 0L, fin = false,
                    });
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
                    Ttl: Math.Max(0, RoomRules.ListedTimeoutMs - (now - group.Max(r => r.SeenAt))));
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

        var state = await QueryRoomAsync(SelectRoom, new { code });
        if (state.Room is null) return ApiResult.Error(404, "房间不存在，检查一下房号");
        if (state.Room.State != RoomRules.Lobby) return ApiResult.Error(409, "这局已经开始了，等下一局");
        if (!Contains(state.Players, pid) && state.Players.Count >= RoomRules.MaxPlayers) return RoomFull();

        state = await QueryRoomAsync(UpsertPlayer + SelectRoom, new
        {
            code, pid, now,
            name = p.PlayerName(), model = p.Text("model", 4), color = p.Text("color", 16),
            lap = 1, prog = 0d, tMs = 0L, fin = false,
        });
        return await SnapshotOrClosedAsync(code, pid, now, state);
    }

    /// <summary>
    /// 心跳 + 进度上报，每位玩家每秒约 2.4 次，是全站最热的接口：
    /// 正常情况下更新和读取快照合在一次数据库往返里完成。
    /// </summary>
    public async Task<ApiResult> PollAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        if (pid.Length == 0 || code.Length == 0) return ApiResult.Error(400, "code/pid required");

        // null = 本次没带这个字段，保留原值
        var name = p.Truthy("name") ? p.PlayerName() : null;
        var model = p.Has("model") ? p.TextOrEmpty("model", 4) : null;
        var color = p.Has("color") ? p.TextOrEmpty("color", 16) : null;
        int? lap = p.Has("lap") ? p.ClampInt("lap", 1, 9, 1) : null;
        double? prog = p.Has("prog") ? p.Clamp("prog", 0, 9, 0) : null;
        long? tMs = p.Has("t_ms") ? p.ClampInt("t_ms", 0, 86_400_000, 0) : null;
        bool? fin = p.Has("fin") ? p.Truthy("fin") : null;

        var state = await QueryRoomAsync(
            """
            UPDATE lb_room_players
               SET seen_at = @now, name = COALESCE(@name, name), model = COALESCE(@model, model),
                   color = COALESCE(@color, color), lap = COALESCE(@lap, lap), prog = COALESCE(@prog, prog),
                   t_ms = COALESCE(@tMs, t_ms), fin = COALESCE(@fin, fin)
             WHERE room = @code AND pid = @pid;
            """ + SelectRoom,
            new { code, pid, now, name, model, color, lap, prog, tMs, fin });

        if (state.Room is null) return RoomClosed();
        if (!Contains(state.Players, pid))
        {
            // 行不在了（被清理或首次重连）：大厅里可以重新入座，比赛中不行
            if (state.Room.State != RoomRules.Lobby) return ApiResult.Error(404, "房间已开局");
            if (state.Players.Count >= RoomRules.MaxPlayers) return RoomFull();

            state = await QueryRoomAsync(UpsertPlayer + SelectRoom, new
            {
                code, pid, now,
                name = name ?? Defaults.PlayerName, model = model ?? "", color = color ?? "",
                lap = lap ?? 1, prog = prog ?? 0, tMs = tMs ?? 0, fin = fin ?? false,
            });
        }
        return await SnapshotOrClosedAsync(code, pid, now, state);
    }

    public async Task<ApiResult> StartAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        var state = await QueryAsHostAsync(code, pid, "只有房主可以开始对战");
        if (state.Room!.State == RoomRules.Race) return await SnapshotAsync(code, pid, now, state);
        if (state.Players.Count == 0) return ApiResult.Error(400, "房间里还没有人");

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

    public async Task<ApiResult> ChangeTrackAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        var state = await QueryAsHostAsync(code, pid, "只有房主可以换赛道");
        if (state.Room!.State != RoomRules.Lobby) return ApiResult.Error(409, "已经开始，不能换赛道");

        state = await QueryRoomAsync(
            "UPDATE lb_rooms SET track = @track, updated_at = @now WHERE id = @code;" + SelectRoom,
            new { code, now, track = TrackOf(p) });
        return await SnapshotAsync(code, pid, now, state);
    }

    public async Task<ApiResult> LeaveAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        if (code.Length == 0 || pid.Length == 0) return ApiResult.Error(400, "code/pid required");

        var state = await QueryRoomAsync(
            "DELETE FROM lb_room_players WHERE room = @code AND pid = @pid;" + SelectRoom, new { code, pid });
        if (state.Players.Count == 0)
        {
            if (state.Room is not null) await db.ExecuteAsync(DeleteRoomIfEmpty, new { code });
            return ApiResult.Ok(new RoomResponse { Closed = true });
        }

        if (state.Room is { } room && room.Host == pid) await HandOverHostAsync(room, state.Players[0].Pid, now);
        var snapshot = await BuildSnapshotAsync(code, pid, now, state);
        return ApiResult.Ok((snapshot ?? new RoomResponse()) with { Left = true });
    }

    // ---------------------------------------------------------------- 快照

    private async Task<ApiResult> SnapshotAsync(string code, string pid, long now, RoomState state) =>
        ApiResult.Ok(await BuildSnapshotAsync(code, pid, now, state) ?? new RoomResponse());

    private async Task<ApiResult> SnapshotOrClosedAsync(string code, string pid, long now, RoomState state) =>
        await BuildSnapshotAsync(code, pid, now, state) is { } snapshot ? ApiResult.Ok(snapshot) : RoomClosed();

    /// <summary>组装房间快照；大厅状态下顺带踢掉掉线的人，人走光则关房并返回 null。</summary>
    private async Task<RoomResponse?> BuildSnapshotAsync(string code, string pid, long now, RoomState state)
    {
        if (state.Room is not { } room) return null;
        var players = state.Players;

        if (room.State == RoomRules.Lobby)
        {
            var aliveAfter = now - RoomRules.LobbyTimeoutMs;
            if (players.RemoveAll(x => x.SeenAt < aliveAfter) > 0)
            {
                const string evict = "DELETE FROM lb_room_players WHERE room = @code AND seen_at < @aliveAfter;";
                if (players.Count == 0)
                {
                    await db.ExecuteAsync(evict + DeleteRoomIfEmpty, new { code, aliveAfter });
                    return null;
                }
                await db.ExecuteAsync(evict, new { code, aliveAfter });
                if (!players.Exists(x => x.Pid == room.Host)) await HandOverHostAsync(room, players[0].Pid, now);
            }
        }

        return new RoomResponse
        {
            Now = now,
            Me = pid,
            Room = new RoomInfo(
                room.Id,
                room.Track is { Length: > 0 } t ? t : Defaults.Track,
                room.Laps == 0 ? 3 : room.Laps,
                room.State is { Length: > 0 } s ? s : RoomRules.Lobby,
                room.Host,
                room.StartAt,
                players.Count >= RoomRules.MaxPlayers),
            Players = players
                .Order(RaceOrder.Instance)
                .Select((x, i) => new RoomPlayer(
                    x.Pid, NameOf(x.Name), x.Model, x.Color, x.Lap == 0 ? 1 : x.Lap, x.Prog, x.TMs, x.Fin,
                    now - x.SeenAt < RoomRules.OnlineWindowMs, i + 1))
                .ToList(),
        };
    }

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
    private static bool Contains(List<RoomPlayerRow> players, string pid) =>
        players.Exists(x => string.Equals(x.Pid, pid, StringComparison.OrdinalIgnoreCase));

    private static string NameOf(string name) => name.Length > 0 ? name : Defaults.PlayerName;

    private static string TrackOf(Payload p) => p.Text("track", 24, Defaults.Track) is { Length: > 0 } t ? t : Defaults.Track;

    private static ApiResult RoomFull() => ApiResult.Error(409, "房间满了（最多 5 人）");

    private static ApiResult RoomClosed() => ApiResult.Error(404, "房间已关闭");
}
