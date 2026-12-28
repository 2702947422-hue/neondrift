using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NeonDrift.Api.Configuration;
using NeonDrift.Api.Features.Accounts;
using NeonDrift.Api.Features.Leaderboard;
using NeonDrift.Api.Features.Players;
using NeonDrift.Api.Features.Recharge;
using NeonDrift.Api.Features.Rooms;
using NeonDrift.Api.Features.Social;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Tests;

public class PlayerIdentityTests
{
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static Payload Of(string json) => new(JsonDocument.Parse(json).RootElement);
    private static PlayerIdentityService Service() => new(null!, new AccountService(null!, new SecretHasher()), Options(allowUnbound: false));

    private static ApiOptions Options(bool allowUnbound) => ApiOptions.FromEnvironment(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["IDENTITY_ALLOW_UNBOUND"] = allowUnbound ? null : "0" }).Build());

    /// <summary>走完整的入口分发，确认三个私信接口都套了校验；没有数据库，走到业务代码就会是 500。</summary>
    [Theory]
    [InlineData("dmsend")]
    [InlineData("dmpoll")]
    [InlineData("dmread")]
    [InlineData("DM_Poll")]
    public async Task MessageOperations_RejectRequestsWithoutCredentials(string op)
    {
        var (status, body) = await PostAsync($$"""{"op":"{{op}}","pid":"a","to":"b","peer":"b","text":"hi"}""");
        Assert.Equal(401, status);
        Assert.Contains("缺少身份凭证", body);
        Assert.Equal(400, (await PostAsync($$"""{"op":"{{op}}","key":"{{Key}}"}""")).Status);
    }

    /// <summary>关掉“未绑定先放行”后，好友、邀请、房间接口不带凭证都到不了业务代码。</summary>
    [Theory]
    [InlineData("social")]
    [InlineData("friendadd")]
    [InlineData("frienddel")]
    [InlineData("invite")]
    [InlineData("inviteack")]
    [InlineData("roomcreate")]
    [InlineData("roomjoin")]
    [InlineData("room_poll")]
    [InlineData("roomlive")]
    [InlineData("roomstart")]
    [InlineData("roomrematch")]
    [InlineData("roomtrack")]
    [InlineData("roomkick")]
    [InlineData("roomleave")]
    public async Task SocialAndRoomOperations_AreGuarded(string op)
    {
        var (status, body) = await PostAsync($$"""{"op":"{{op}}","pid":"a","code":"ABCDE","target":"b","to":"b"}""");
        Assert.Equal(401, status);
        Assert.Contains("缺少身份凭证", body);
        Assert.Equal(400, (await PostAsync($$"""{"op":"{{op}}","code":"ABCDE"}""")).Status);
    }

    [Fact]
    public void UnboundPlayers_ArePassedOnlyWithoutCredentialsAndOnlyWhenAllowed()
    {
        Assert.True(PlayerKeyRow.Allows(null, "", hasCredential: false, allowUnbound: true));
        Assert.False(PlayerKeyRow.Allows(null, "", hasCredential: false, allowUnbound: false));
        Assert.False(PlayerKeyRow.Allows(null, "h1", hasCredential: true, allowUnbound: true));

        // 绑定过的 pid，放行开着也必须带对凭证；归了账号（密钥列为空）的也一样
        var guest = new PlayerKeyRow { KeyHash = "h1" };
        Assert.False(PlayerKeyRow.Allows(guest, "", hasCredential: false, allowUnbound: true));
        Assert.False(PlayerKeyRow.Allows(guest, "h2", hasCredential: true, allowUnbound: true));
        Assert.True(PlayerKeyRow.Allows(guest, "h1", hasCredential: true, allowUnbound: true));
        Assert.False(PlayerKeyRow.Allows(new PlayerKeyRow(), "", hasCredential: false, allowUnbound: true));
    }

    [Fact]
    public void AllowUnbound_IsOnByDefault()
    {
        Assert.True(Options(allowUnbound: true).AllowUnboundPlayers);
        Assert.False(Options(allowUnbound: false).AllowUnboundPlayers);
    }

    [Fact]
    public void PassCache_ExpiresAndIsPerCredential()
    {
        var cache = new PassCache();
        cache.Add(PassCache.Key("Pid-A", "h1", ""), 1_000);
        Assert.True(cache.Has(PassCache.Key("pid-a", "h1", ""), 1_000 + PassCache.TtlMs - 1));
        Assert.False(cache.Has(PassCache.Key("pid-a", "h1", ""), 1_000 + PassCache.TtlMs));
        Assert.False(cache.Has(PassCache.Key("pid-a", "h2", ""), 1_000));
        Assert.False(cache.Has(PassCache.Key("pid-a", "", "h1"), 1_000));
        Assert.False(cache.Has(PassCache.Key("pid-a", "", ""), 1_000));

        cache.Clear();
        Assert.False(cache.Has(PassCache.Key("pid-a", "h1", ""), 1_000));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0")]
    public async Task MalformedKey_IsTreatedAsMissing(string key)
    {
        var called = false;
        var guarded = Service().Require((_, _) => { called = true; return Task.FromResult(ApiResult.Ok(new OkResponse())); });
        Assert.Equal(401, (await guarded(Of($$"""{"pid":"a","key":"{{key}}"}"""), 1)).Status);
        Assert.False(called);

        var error = await Assert.ThrowsAsync<ApiException>(() => Service().ClaimAsync(Of($$"""{"pid":"a","key":"{{key}}"}"""), 1));
        Assert.Equal(400, error.Result.Status);
    }

    [Fact]
    public async Task BindAndMerge_RequireLogin()
    {
        var request = Of($$"""{"pid":"a","key":"{{Key}}"}""");
        Assert.Equal(401, (await Service().BindAsync(request, 1)).Status);
        Assert.Equal(401, (await Service().MergeFriendsAsync(request, 1)).Status);
    }

    [Fact]
    public void Accepts_OnlyTheBoundKeyOrTheOwningAccount()
    {
        var guest = new PlayerKeyRow { KeyHash = "h1" };
        Assert.True(guest.Accepts("h1"));
        Assert.False(guest.Accepts("h2"));
        Assert.False(guest.Accepts(""));

        // 归了账号：密钥列为空，不能被“没带密钥”蒙混过去
        var account = new PlayerKeyRow { KeyHash = null };
        Assert.False(account.Accepts(""));
        Assert.False(account.Accepts("h1"));
        Assert.True(new PlayerKeyRow { KeyHash = null, ByAccount = 1 }.Accepts(""));
    }

    [Fact]
    public void BoundResponse_IsRegisteredForSerialization() => Assert.Equal(
        """{"ok":true,"pid":"p1","friends":2}""",
        Encoding.UTF8.GetString(ApiResult.Ok(new PlayerBoundResponse(true, "p1", 2)).ToJson()));

    [Fact]
    public void Room_LastPageToEnterWins()
    {
        var room = new LiveRoom();
        room.Enter("a", "page1");
        Assert.False(room.IsReplaced("a", "page1"));
        room.Enter("A", "page2");
        Assert.True(room.IsReplaced("a", "page1"));
        Assert.False(room.IsReplaced("a", "page2"));
        Assert.False(room.IsReplaced("a", ""));        // 旧客户端不带页面编号
        Assert.False(room.IsReplaced("b", "page1"));
    }

    [Fact]
    public void Room_FirstHeartbeatAfterRestartTakesTheSeat()
    {
        var room = new LiveRoom();
        room.UpdateProfile("a", null, null, busy: false);
        Assert.False(room.IsReplaced("a", "page1"));
        Assert.True(room.IsReplaced("a", "page2"));
    }

    private static async Task<(int Status, string Body)> PostAsync(string json)
    {
        var live = new LiveRooms();
        var accounts = new AccountService(null!, new SecretHasher());
        var options = Options(allowUnbound: false);
        var endpoint = new ApiEndpoint(
            new LeaderboardService(null!, NullLogger<LeaderboardService>.Instance), new RoomService(null!, live), new SocialService(null!), new MessageService(null!),
            new PlayerIdentityService(null!, accounts, options), accounts, new RechargeService(null!, accounts, options), null!, options,
            NullLogger<ApiEndpoint>.Instance);

        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var body = new MemoryStream();
        context.Response.Body = body;
        await endpoint.HandleAsync(context);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }
}
