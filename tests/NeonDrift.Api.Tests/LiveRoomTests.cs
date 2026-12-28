using System.Text.Json;
using NeonDrift.Api.Features.Rooms;

namespace NeonDrift.Api.Tests;

public class LiveRoomTests
{
    private const long Start = 1_000_000;
    private static readonly double[] Pose = [1, 0, 2, 0.5, 10, 0];

    private static RoomRow Lobby => new() { Id = "ABCDE", State = RoomRules.Lobby };
    private static RoomRow Race(long startAt = Start) => new() { Id = "ABCDE", State = RoomRules.Race, StartAt = startAt };
    private static RoomPlayerRow Row(string pid, long seenAt, bool fin = false, int lap = 1) =>
        new() { Pid = pid, SeenAt = seenAt, Fin = fin, Lap = lap };

    [Fact]
    public void GateClosesTenSecondsAfterFirstFinish_AndEveryoneSeesTheSameTime()
    {
        var room = new LiveRoom();
        Assert.Equal(new RaceStatus(0, false), room.Sync(Race(), [Row("a", Start), Row("b", Start)], Start));

        var finish = Start + 60_000;
        RaceStatus At(long now) => room.Sync(Race(), [Row("a", now, fin: true), Row("b", now)], now);
        Assert.Equal(new RaceStatus(finish + 10_000, false), At(finish));
        Assert.Equal(new RaceStatus(finish + 10_000, false), At(finish + 9_000));
        Assert.False(At(finish + 13_000).Over);
        Assert.True(At(finish + 13_500).Over);
    }

    [Fact]
    public void RaceEndsEarly_WhenEveryoneFinishedOrGaveUp()
    {
        var room = new LiveRoom();
        var now = Start + 50_000;
        room.Sync(Race(), [Row("a", now), Row("b", now)], now);
        room.Heartbeat(Race(), "b", null, away: false, gaveUp: true, now);
        Assert.False(room.Sync(Race(), [Row("a", now), Row("b", now)], now + 5_000).Over);

        RoomPlayerRow[] rows = [Row("a", now + 6_000, fin: true), Row("b", now)];
        Assert.False(room.Sync(Race(), [.. rows], now + 6_000).Over);
        Assert.True(room.Sync(Race(), [.. rows], now + 6_000 + RoomRules.ResultHoldMs).Over);
    }

    [Fact]
    public void DisconnectedAndWaitingPlayers_DoNotKeepTheRaceOpen()
    {
        var room = new LiveRoom();
        var now = Start + 60_000;
        Assert.False(room.Sync(Race(), [Row("a", now), Row("late", now, lap: 0)], now).Over);
        Assert.True(room.Sync(Race(), [Row("a", now - RoomRules.LobbyTimeoutMs), Row("late", now, lap: 0)], now).Over);
    }

    [Fact]
    public void NextRace_StartsWithCleanState()
    {
        var room = new LiveRoom();
        room.Sync(Race(), [Row("a", Start, fin: true), Row("b", Start)], Start);
        room.Exchange("a", Pose, Start, 1, Start);
        room.Sync(Lobby, [Row("a", Start), Row("b", Start)], Start);

        var next = Start + 90_000;
        Assert.Equal(default, room.Sync(Race(next), [Row("a", next), Row("b", next)], next));
        Assert.Empty(room.Exchange("b", null, 0, 0, next));
    }

    [Fact]
    public void Exchange_ReturnsOthersOnly_IgnoresLateSamplesAndStrangers()
    {
        var room = new LiveRoom();
        room.Sync(Race(), [Row("a", Start), Row("b", Start)], Start);
        Assert.Empty(room.Exchange("a", Pose, Start + 200, 0.2, Start + 200));
        room.Exchange("a", [9, 9, 9, 9, 9, 9], Start + 100, 0.1, Start + 210);

        var seen = Assert.Single(room.Exchange("b", Pose, Start + 220, 0.3, Start + 220));
        Assert.Equal(("a", Start + 200, 0.2), (seen.Pid, seen.At, seen.Prog));
        Assert.Same(Pose, seen.P);

        Assert.Empty(room.Exchange("stranger", Pose, Start + 230, 1, Start + 230));
        Assert.Single(room.Exchange("b", null, 0, 0, Start + 240));
        Assert.Empty(room.Exchange("b", null, 0, 0, Start + 6_000)); // 太久没更新的位置不再下发
    }

    private static List<ItemEvent> Events(string json) => ItemLog.Read(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void ItemEvents_ReachOthersOnce_EvenWhenResent()
    {
        var room = new LiveRoom();
        room.Sync(Race(), [Row("a", Start), Row("b", Start)], Start);

        var sent = Events("""[{"id":1,"k":"banana","v":[0.5,2]},{"id":2,"k":"missile","to":"b"}]""");
        var mine = room.ExchangeItems("a", Start, sent, 0, Start + 100)!.Value;
        Assert.Equal(2, mine.Ack);
        Assert.Empty(mine.Events);
        Assert.Equal(2, room.ExchangeItems("a", Start, sent, 0, Start + 200)!.Value.Ack);

        var seen = room.ExchangeItems("b", Start, [], 0, Start + 300)!.Value.Events;
        Assert.Equal([("a", "banana", ""), ("a", "missile", "b")], seen.Select(e => (e.Pid, e.K, e.To)));
        Assert.Equal(Start + 100, seen[0].At);
        Assert.Empty(room.ExchangeItems("b", Start, [], seen[^1].Seq, Start + 400)!.Value.Events);
    }

    [Fact]
    public void ItemEvents_BelongToOneRace()
    {
        var room = new LiveRoom();
        room.Sync(Race(), [Row("a", Start), Row("b", Start)], Start);
        room.ExchangeItems("a", Start, Events("""[{"id":7,"k":"smog"}]"""), 0, Start);
        Assert.Null(room.ExchangeItems("stranger", Start, [], 0, Start));

        var next = Start + 90_000;
        room.Sync(Race(next), [Row("a", next), Row("b", next)], next);
        Assert.Null(room.ExchangeItems("a", Start, Events("""[{"id":8,"k":"smog"}]"""), 0, next)); // 上一局迟到的
        Assert.Empty(room.ExchangeItems("b", next, [], 0, next)!.Value.Events);
        Assert.Equal(1, room.ExchangeItems("a", next, Events("""[{"id":1,"k":"smog"}]"""), 0, next)!.Value.Ack); // 编号重新从 1 数
    }

    [Theory]
    [InlineData("null", 0)]
    [InlineData("""[{"id":1,"k":"smog"}]""", 1)]
    [InlineData("""[{"id":0,"k":"smog"},{"id":1,"k":""},{"id":2},5]""", 0)]
    [InlineData("""[{"id":1,"k":"smog","v":[1,"2"]},{"id":2,"k":"smog","v":[1e9]},{"id":3,"k":"smog","v":[1,2,3,4,5,6,7]}]""", 0)]
    public void ReadItemEvents_DropsMalformedEntries(string json, int kept) => Assert.Equal(kept, Events(json).Count);

    [Fact]
    public void Mode_IsRestoredByHeartbeat_ButNeverOverwritten()
    {
        var room = new LiveRoom();
        Assert.Equal("normal", room.Mode);
        room.RestoreMode("item");
        Assert.Equal("item", room.Mode);
        room.RestoreMode("normal");
        Assert.Equal("item", room.Mode);
        room.Mode = "speed";
        Assert.Equal("speed", room.Mode);
        room.Mode = "whatever";
        Assert.Equal("normal", room.Mode);
    }

    [Fact]
    public void AwayPlayer_KeepsSeatLonger()
    {
        var room = new LiveRoom();
        room.Heartbeat(Lobby, "a", true, away: true, gaveUp: false, Start);
        Assert.Equal(RoomRules.AwayTimeoutMs, room.TimeoutOf("a"));
        room.Heartbeat(Lobby, "a", null, away: false, gaveUp: false, Start);
        Assert.Equal(RoomRules.LobbyTimeoutMs, room.TimeoutOf("a"));
        Assert.True(room.Of("a").Ready); // 没带 ready 时保持原值
    }

    [Fact]
    public void Profile_KeepsLastValues_WhenHeartbeatOmitsThem()
    {
        var room = new LiveRoom();
        room.UpdateProfile("a", "f-race", "老练车手", busy: true);
        room.UpdateProfile("A", null, null, busy: false);
        var player = room.Of("a");
        Assert.Equal(("f-race", "老练车手", false), (player.Look, player.Title, player.Busy));
    }

    [Fact]
    public void KickedPlayer_CannotReturnForTenMinutes()
    {
        var room = new LiveRoom();
        room.Kick("a", Start);
        Assert.True(room.IsKicked("A", Start + 60_000));
        Assert.False(room.IsKicked("a", Start + 600_000));
    }

    [Theory]
    [InlineData("[1,2,3,4,5,6]", true)]
    [InlineData("[1,2,3]", false)]
    [InlineData("""[1,2,3,4,5,"6"]""", false)]
    [InlineData("[1,2,3,4,5,1e9]", false)]
    [InlineData("null", false)]
    public void ReadPose_RejectsMalformedInput(string json, bool valid) =>
        Assert.Equal(valid, LiveRoom.ReadPose(JsonDocument.Parse(json).RootElement) is not null);
}
