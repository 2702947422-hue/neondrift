using NeonDrift.Api.Features.Rooms;
using NeonDrift.Api.Features.Social;

namespace NeonDrift.Api.Data;

/// <summary>定时清理过期房间和邀请。旧版在请求里按概率顺手删，会随机拖慢某次请求。</summary>
public sealed class ExpiredDataCleaner(Database db, ILogger<ExpiredDataCleaner> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                // 房间内玩家由外键级联删除
                await db.ExecuteAsync(
                    """
                    DELETE FROM lb_rooms WHERE created_at < @roomsBefore;
                    DELETE FROM lb_invites WHERE ts < @invitesBefore;
                    """,
                    new { roomsBefore = now - RoomRules.RoomLifetimeMs, invitesBefore = now - SocialService.InviteRetentionMs });
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("清理过期数据失败：{Reason}", e.Message);
            }
        }
    }
}
