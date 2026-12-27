using MySqlConnector;
using NeonDrift.Api.Data;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Leaderboard;

/// <summary>单机排行榜：每 3 天一期，跨期自动换榜。</summary>
public sealed class LeaderboardService(Database db, ILogger<LeaderboardService> logger)
{
    public const long SeasonMs = 3 * 86_400_000L;

    // 同分按入库先后排，(track, season, total) 索引天然满足这个顺序，不需要额外排序
    private const string TopSql =
        """
        SELECT name, total, best, drift, model, color, ts
          FROM lb_scores
         WHERE track = @track AND season = @season
         ORDER BY total, id
         LIMIT @limit
        """;

    public async Task<ApiResult> ListAsync(Payload p, long now)
    {
        var track = p.Text("track", 32, Defaults.Track) is { Length: > 0 } t ? t : Defaults.Track;
        var requested = JsCoercion.ParseLeadingInt(p["limit"]) is { } n and not 0 ? n : 20;
        var limit = (int)Math.Clamp(requested, 1, 50);

        try
        {
            var scores = await db.QueryAsync<Score>(TopSql, new { track, season = now / SeasonMs, limit });
            return ApiResult.Ok(Respond(scores, null, now));
        }
        catch (MySqlException e)
        {
            logger.LogError(e, "读榜失败");
            return new ApiResult(502, new ErrorResponse("db read failed", 502, Scores: []));
        }
    }

    public async Task<ApiResult> SubmitAsync(Payload p, long now)
    {
        var track = p.Text("track", 32);
        var name = JsCoercion.Trim(p.Text("name", 24));
        var total = JsCoercion.Round(p.Number("total"));

        if (track.Length == 0) return ApiResult.Error(400, "track required");
        if (name.Length == 0) return ApiResult.Error(400, "name required");
        if (!(total is >= 5_000 and <= 3_600_000)) return ApiResult.Error(400, "total out of range");

        var best = JsCoercion.Round(OrElse(p.Number("best"), total));
        var drift = Math.Floor(OrElse(p.Number("drift"), 0));
        var ts = JsCoercion.Round(OrElse(p.Number("ts"), now));
        var season = now / SeasonMs;

        List<Score> scores;
        try
        {
            // INSERT IGNORE 会把越界也静默截断，这里只容忍唯一键冲突（同一成绩重复上报）
            scores = await db.QueryAsync<Score>(
                """
                INSERT INTO lb_scores (track, name, total, best, drift, model, color, ts, season)
                VALUES (@track, @name, @total, @best, @drift, @model, @color, @ts, @season)
                    ON DUPLICATE KEY UPDATE id = id;
                """ + TopSql,
                new
                {
                    track, name, season, limit = 20,
                    total = (long)total,
                    best = Database.Numeric(double.IsFinite(best) ? best : total),
                    drift = Database.Numeric(double.IsFinite(drift) ? drift : 0),
                    ts = Database.Numeric(ts),
                    model = p.Text("model", 16),
                    color = p.Text("color", 16),
                });
        }
        catch (MySqlException e)
        {
            logger.LogError(e, "成绩写入失败");
            return new ApiResult(502, new ErrorResponse("db write failed", 502, Database.Describe(e)));
        }

        var rank = scores.FindIndex(s => s.Ts == ts && s.Name == name) + 1;
        return ApiResult.Ok(Respond(scores, rank, now));
    }

    private static LeaderboardResponse Respond(List<Score> scores, int? rank, long now)
    {
        var season = now / SeasonMs;
        return new(scores, rank, scores.Count, true, season, SeasonMs, (season + 1) * SeasonMs);
    }

    private static double OrElse(double value, double fallback) => double.IsNaN(value) || value == 0 ? fallback : value;
}
