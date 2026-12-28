using Dapper;
using MySqlConnector;
using NeonDrift.Api.Data;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Social;

/// <summary>好友私信：发送、按消息编号增量拉取、标记已读。只管收发，pid 是不是本人由入口统一校验。</summary>
public sealed class MessageService(Database db)
{
    public const int MaxLength = 200;
    private const int PageSize = 200;

    /// <summary>只有好友之间能发；cid 由客户端生成，同一条重发多少次都只存一份。</summary>
    public async Task<ApiResult> SendAsync(Payload p, long now)
    {
        var (pid, to, cid) = (p.PlayerId(), p.Ids("to", 1).FirstOrDefault(""), p.Text("cid", 48));
        var text = JsCoercion.Trim(p.Text("text", MaxLength));
        if (pid.Length == 0) return ApiResult.Error(400, "pid required");
        if (to.Length == 0) return ApiResult.Error(400, "to required");
        if (string.Equals(to, pid, StringComparison.OrdinalIgnoreCase)) return ApiResult.Error(400, "不能给自己发私信");
        if (text.Length == 0) return ApiResult.Error(400, "消息不能为空");

        int added;
        try
        {
            added = await db.ExecuteAsync(
                """
                INSERT INTO lb_dms (from_pid, to_pid, from_name, text, cid, ts)
                SELECT @pid, @to, @name, @text, @cid, @now FROM lb_friends WHERE owner = @pid AND friend = @to
                """,
                new { pid, to, name = p.PlayerName(), text, cid = cid.Length > 0 ? cid : null, now });
        }
        catch (MySqlException e) when (Database.IsDuplicateKey(e))
        {
            added = 1;      // 上次已经存进去了，只是客户端没收到回复
        }
        return added > 0 ? ApiResult.Ok(new MessageSentResponse(true, cid, now)) : ApiResult.Error(403, "还不是好友，先加好友再私聊");
    }

    /// <summary>after 之后我收到的和我发出的，外加每位好友的未读条数。</summary>
    public async Task<ApiResult> PollAsync(Payload p, long now)
    {
        var pid = p.PlayerId();
        if (pid.Length == 0) return ApiResult.Error(400, "pid required");
        var after = (long)p.Clamp("after", 0, long.MaxValue / 2, 0);

        var (rows, unread) = await db.QueryMultipleAsync(
            """
            SELECT id, from_pid, to_pid, from_name, text, cid, ts, `read`
              FROM lb_dms WHERE (to_pid = @pid OR from_pid = @pid) AND id > @after ORDER BY id LIMIT @limit;
            SELECT from_pid AS pid, COUNT(*) AS count FROM lb_dms WHERE to_pid = @pid AND `read` = 0 GROUP BY from_pid;
            """,
            new { pid, after, limit = PageSize },
            async grid => ((await grid.ReadAsync<MessageRow>()).AsList(), (await grid.ReadAsync<UnreadRow>()).AsList()));

        return ApiResult.Ok(new MessagesResponse(true, rows.ConvertAll(Message.Of),
            rows.Count > 0 ? rows[^1].Id : after, unread.ToDictionary(x => x.Pid, x => x.Count), now));
    }

    public async Task<ApiResult> MarkReadAsync(Payload p, long now)
    {
        var (pid, peer) = (p.PlayerId(), p.Text("peer", 40));
        if (pid.Length == 0 || peer.Length == 0) return ApiResult.Error(400, "pid/peer required");
        await db.ExecuteAsync("UPDATE lb_dms SET `read` = 1 WHERE to_pid = @pid AND from_pid = @peer AND `read` = 0", new { pid, peer });
        return ApiResult.Ok(new OkResponse());
    }
}
