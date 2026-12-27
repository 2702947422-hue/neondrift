using System.Text;
using NeonDrift.Api.Features.Accounts;
using NeonDrift.Api.Features.Rooms;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Tests;

public class ResponseTests
{
    private static string Json(object body) => Encoding.UTF8.GetString(ApiResult.Ok(body).ToJson());

    [Fact]
    public void LoginWithoutSave_StillReturnsNullSaveField() => Assert.Equal(
        """{"ok":true,"token":"t","user":{"username":"车手"},"save":null}""",
        Json(new AccountResponse { Token = "t", User = new UserInfo("车手"), IncludeSave = true }));

    [Fact]
    public void CloudSave_IsPassedThroughVerbatim()
    {
        // 孤立代理项是合法 JSON 但不是合法文本，重新序列化会抛异常，必须原样透传
        var user = new UserRow { SaveTs = 5, SaveData = """{"ts":1,"keys":{"a":"\ud83d","n":1.50}}""" };
        Assert.Equal(
            """{"ok":true,"save":{"ts":5,"keys":{"a":"\ud83d","n":1.50}}}""",
            Json(new AccountResponse { IncludeSave = true, CloudSave = CloudSave.From(user) }));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("5")]
    [InlineData("")]
    public void CloudSave_IgnoresCorruptData(string data) => Assert.Null(CloudSave.From(new UserRow { SaveData = data }));

    [Fact]
    public void ErrorBody_OmitsUnusedFields() => Assert.Equal("""{"error":"房间已关闭"}""", Json(new ErrorResponse("房间已关闭")));

    [Fact]
    public void RaceOrder_FinishedByTimeThenProgressThenName()
    {
        RoomPlayerRow[] rows =
        [
            new() { Name = "zed", Prog = 1 }, new() { Name = "Abe", Prog = 1 }, new() { Name = "lead", Prog = 2 },
            new() { Name = "slow", Fin = true, TMs = 90 }, new() { Name = "fast", Fin = true, TMs = 80 },
        ];
        Assert.Equal("fast,slow,lead,Abe,zed", string.Join(',', rows.Order(RaceOrder.Instance).Select(x => x.Name)));
    }
}
