using System.Security.Cryptography;
using Dapper;
using MySqlConnector;
using NeonDrift.Api.Data;
using NeonDrift.Api.Features.Rooms;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Social;

/// <summary>在线状态、好友码、好友关系和房间邀请。</summary>
public sealed class SocialService(Database db)
{
    public const long InviteRetentionMs = 3_600_000;
    private const long InviteTtlMs = 15 * 60_000;
    private const long OnlineWindowMs = 40_000;
    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private const string SelectFriends =
        """

        SELECT f.friend, f.friend_name, p.name, p.room, p.seen_at
          FROM lb_friends f LEFT JOIN lb_players p ON p.pid = f.friend
         WHERE f.owner = @pid ORDER BY f.friend;
        """;

    // 同一账号两台设备在线：停在菜单的那台不带房号，不能把另一台正在用的房间冲掉
    private const string UpdatePresence =
        """
        UPDATE lb_players
           SET name = @name, seen_at = @now,
               room = IF(@room = '' AND EXISTS (SELECT 1 FROM lb_room_players r
                                                 WHERE r.room = lb_players.room AND r.pid = @pid AND r.seen_at > @now - 25000), room, @room)
         WHERE pid = @pid;
        """;

    /// <summary>一次拿全“我的好友码 + 好友列表 + 未读邀请”，同时刷新在线心跳。</summary>
    public async Task<ApiResult> SyncAsync(Payload p, long now)
    {
        var pid = p.PlayerId();
        if (pid.Length == 0) return ApiResult.Error(400, "pid required");
        var (name, room) = (p.PlayerName(), p.RoomCode("room"));

        var (code, friends, invites) = await db.QueryMultipleAsync(
            UpdatePresence + "SELECT code FROM lb_players WHERE pid = @pid;" + SelectFriends +
            """

            SELECT id, from_pid, from_name, code, track, ts
              FROM lb_invites
             WHERE to_pid = @pid AND seen = 0 AND ts > @invitesAfter
             ORDER BY ts DESC LIMIT 5;
            """,
            new { pid, name, room, now, invitesAfter = now - InviteTtlMs },
            async grid => (
                await grid.ReadFirstOrDefaultAsync<string>(),
                (await grid.ReadAsync<FriendRow>()).AsList(),
                (await grid.ReadAsync<InviteRow>()).AsList()));

        code ??= await RegisterPlayerAsync(pid, name, room, now);
        if (code is null) return ApiResult.Error(503, "好友码分配失败，再试一次");

        return ApiResult.Ok(new SocialResponse(true, code, ToFriends(friends, now), invites.ConvertAll(x => new Invite(
            x.Id, x.FromPid, x.FromName is { Length: > 0 } n ? n : Defaults.FriendName, x.Code, x.Track, x.Ts)), now));
    }

    public async Task<ApiResult> AddFriendAsync(Payload p, long now)
    {
        var (pid, target) = (p.PlayerId(), p.FriendCode("target"));
        if (pid.Length == 0) return ApiResult.Error(400, "pid required");
        if (p.Text("player", 40) is { Length: > 0 } roommate) return await AddRoommateAsync(pid, roommate, p.RoomCode(), now);
        if (target.Length == 0) return ApiResult.Error(400, "好友码不能为空");

        var (friend, myName) = await db.QueryMultipleAsync(
            "SELECT pid, name FROM lb_players WHERE code = @target; SELECT name FROM lb_players WHERE pid = @pid;",
            new { pid, target },
            async grid => (await grid.ReadFirstOrDefaultAsync<PlayerRow>(), await grid.ReadFirstOrDefaultAsync<string>()));
        if (friend is null) return ApiResult.Error(404, "没有这个好友码");
        if (friend.Pid == pid) return ApiResult.Error(400, "不能加自己哦");

        return await BefriendAsync(pid, myName, friend, now);
    }

    /// <summary>同一间房里的车手直接加好友，不用好友码；必须两个人此刻都在这间房。</summary>
    private async Task<ApiResult> AddRoommateAsync(string pid, string target, string room, long now)
    {
        if (string.Equals(pid, target, StringComparison.OrdinalIgnoreCase)) return ApiResult.Error(400, "不能加自己哦");

        var seated = await db.QueryAsync<PlayerRow>(
            "SELECT pid, name FROM lb_room_players WHERE room = @room AND pid IN (@pid, @target)", new { room, pid, target });
        PlayerRow? Seat(string id) => seated.Find(x => string.Equals(x.Pid, id, StringComparison.OrdinalIgnoreCase));
        if (Seat(pid) is not { } me) return ApiResult.Error(403, "你已经不在这间房里了");
        if (Seat(target) is not { } friend) return ApiResult.Error(404, "对方已经离开房间");
        return await BefriendAsync(pid, me.Name, friend, now);
    }

    /// <summary>双向写：一方添加即成好友，两边都能互相邀请。</summary>
    private async Task<ApiResult> BefriendAsync(string pid, string? myName, PlayerRow friend, long now)
    {
        var friends = await db.QueryAsync<FriendRow>(
            """
            INSERT INTO lb_friends (owner, friend, friend_name, ts)
            VALUES (@pid, @friendPid, @friendName, @now), (@friendPid, @pid, @myName, @now)
                ON DUPLICATE KEY UPDATE friend_name = VALUES(friend_name), ts = VALUES(ts);
            """ + SelectFriends,
            new
            {
                pid, now, friendPid = friend.Pid, friendName = friend.Name,
                myName = myName is { Length: > 0 } n ? n : Defaults.PlayerName,
            });
        return ApiResult.Ok(new FriendsResponse(true, ToFriends(friends, now), new FriendRef(friend.Pid, friend.Name)));
    }

    public async Task<ApiResult> RemoveFriendAsync(Payload p, long now)
    {
        var (pid, target) = (p.PlayerId(), p.Text("target", 40));
        if (pid.Length == 0 || target.Length == 0) return ApiResult.Error(400, "pid/target required");

        var friends = await db.QueryAsync<FriendRow>(
            """
            DELETE FROM lb_friends WHERE owner = @pid AND friend = @target;
            DELETE FROM lb_friends WHERE owner = @target AND friend = @pid;
            """ + SelectFriends,
            new { pid, target });
        return ApiResult.Ok(new FriendsResponse(true, ToFriends(friends, now)));
    }

    public async Task<ApiResult> InviteAsync(Payload p, long now)
    {
        var (pid, code) = (p.PlayerId(), p.RoomCode());
        var recipients = p.Ids("to", 5);
        recipients.RemoveAll(x => x == pid);
        if (pid.Length == 0 || code.Length == 0) return ApiResult.Error(400, "code/pid required");
        if (recipients.Count == 0) return ApiResult.Error(400, "没有选择好友");

        var room = await db.QueryFirstOrDefaultAsync<RoomRow>("SELECT track, state FROM lb_rooms WHERE id = @code", new { code });
        if (room is null) return ApiResult.Error(404, "房间已关闭，先重新开房");
        if (room.State != RoomRules.Lobby) return ApiResult.Error(409, "这局已经开始了，等下一局再邀请");

        var args = new DynamicParameters(new { pid, code, now, track = room.Track, name = p.PlayerName() });
        for (var i = 0; i < recipients.Count; i++) args.Add("to" + i, recipients[i]);
        var values = string.Join(", ", recipients.Select((_, i) => $"(@to{i}, @pid, @name, @code, @track, @now, 0)"));

        // 同一个人对同一个房间只保留最新一批邀请，避免刷屏
        await db.ExecuteAsync(
            "DELETE FROM lb_invites WHERE from_pid = @pid AND code = @code;" +
            "INSERT INTO lb_invites (to_pid, from_pid, from_name, code, track, ts, seen) VALUES " + values, args);
        return ApiResult.Ok(new InviteSentResponse(true, recipients.Count, code));
    }

    /// <summary>标记邀请已读；不带 ids 表示全部已读。</summary>
    public async Task<ApiResult> AcknowledgeInvitesAsync(Payload p, long now)
    {
        var pid = p.PlayerId();
        if (pid.Length == 0) return ApiResult.Error(400, "pid required");

        var requested = p.Ids("ids", 10);
        var ids = requested.Select(x => long.TryParse(x, out var id) ? id : 0).Where(id => id > 0).ToList();
        if (requested.Count == 0)
            await db.ExecuteAsync("UPDATE lb_invites SET seen = 1 WHERE to_pid = @pid AND seen = 0", new { pid });
        else if (ids.Count > 0)
            await db.ExecuteAsync("UPDATE lb_invites SET seen = 1 WHERE to_pid = @pid AND id IN @ids", new { pid, ids });
        return ApiResult.Ok(new OkResponse());
    }

    /// <summary>首次上线：分配好友码。好友码撞车则换一个；若同一 pid 已被另一台设备抢先建档，沿用已有的码。</summary>
    private async Task<string?> RegisterPlayerAsync(string pid, string name, string room, long now)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var code = RandomNumberGenerator.GetString(CodeAlphabet, 6);
            try
            {
                await db.ExecuteAsync(
                    "INSERT INTO lb_players (pid, name, code, room, seen_at) VALUES (@pid, @name, @code, @room, @now)",
                    new { pid, name, code, room, now });
                return code;
            }
            catch (MySqlException e) when (Database.IsDuplicateKey(e))
            {
                var existing = await db.QueryFirstOrDefaultAsync<string>(
                    UpdatePresence + "SELECT code FROM lb_players WHERE pid = @pid", new { pid, name, room, now });
                if (existing is not null) return existing;
            }
        }
        return null;
    }

    private static List<Friend> ToFriends(List<FriendRow> rows, long now) => rows
        .Select(x => new Friend(
            x.Friend,
            (x.Name ?? x.FriendName) is { Length: > 0 } n ? n : Defaults.PlayerName,
            now - (x.SeenAt ?? 0) < OnlineWindowMs,
            x.Room ?? ""))
        .OrderByDescending(x => x.Online)
        .ThenBy(x => x.Name, DisplayName.Comparer)
        .ToList();
}
