using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Social;

internal sealed class MessageRow
{
    public long Id { get; init; }
    public string FromPid { get; init; } = "";
    public string ToPid { get; init; } = "";
    public string FromName { get; init; } = "";
    public string Text { get; init; } = "";
    public string? Cid { get; init; }
    public long Ts { get; init; }
    public bool Read { get; init; }
}

internal sealed class UnreadRow
{
    public string Pid { get; init; } = "";
    public long Count { get; init; }
}

/// <summary>字段名沿用旧客户端：n = 发送者昵称，m = 正文。</summary>
public sealed record Message(long Id, string Cid, string From, string To, string N, string M, long Ts, bool Read)
{
    internal static Message Of(MessageRow x) =>
        new(x.Id, x.Cid ?? "", x.FromPid, x.ToPid, x.FromName is { Length: > 0 } n ? n : Defaults.FriendName, x.Text, x.Ts, x.Read);
}

public sealed record MessageSentResponse(bool Ok, string Cid, long Ts);

public sealed record MessagesResponse(bool Ok, IReadOnlyList<Message> Msgs, long MaxId, IReadOnlyDictionary<string, long> Unread, long Now);
