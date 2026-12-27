namespace NeonDrift.Api.Features.Social;

internal sealed class FriendRow
{
    public string Friend { get; init; } = "";
    public string FriendName { get; init; } = "";
    /// <summary>对方从未上线过（没有玩家档案）时，以下字段为 null。</summary>
    public string? Name { get; init; }
    public string? Room { get; init; }
    public long? SeenAt { get; init; }
}

internal sealed class InviteRow
{
    public long Id { get; init; }
    public string FromPid { get; init; } = "";
    public string FromName { get; init; } = "";
    public string Code { get; init; } = "";
    public string Track { get; init; } = "";
    public long Ts { get; init; }
}

internal sealed class PlayerRow
{
    public string Pid { get; init; } = "";
    public string Name { get; init; } = "";
}

public sealed record Friend(string Pid, string Name, bool Online, string Room);

public sealed record FriendRef(string Pid, string Name);

public sealed record Invite(long Id, string From, string FromName, string Code, string Track, long Ts);

public sealed record SocialResponse(bool Ok, string Code, IReadOnlyList<Friend> Friends, IReadOnlyList<Invite> Invites, long Now);

public sealed record FriendsResponse(
    bool Ok,
    IReadOnlyList<Friend> Friends,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] FriendRef? Friend = null);

public sealed record InviteSentResponse(bool Ok, int Sent, string Code);
