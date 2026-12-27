namespace NeonDrift.Api.Features.Leaderboard;

public sealed class Score
{
    public string Name { get; init; } = "";
    public long Total { get; init; }
    public long Best { get; init; }
    public long Drift { get; init; }
    public string Model { get; init; } = "";
    public string Color { get; init; } = "";
    public long Ts { get; init; }
}

public sealed record LeaderboardResponse(
    IReadOnlyList<Score> Scores,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? Rank,
    int Count,
    bool Online,
    long Season,
    long SeasonMs,
    long SeasonEndsAt);
