using System.Text;
using System.Text.Json;
using NeonDrift.Api.Features.Social;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Tests;

public class MessageTests
{
    private static Payload Of(string json) => new(JsonDocument.Parse(json).RootElement);
    private static string Json(object body) => Encoding.UTF8.GetString(ApiResult.Ok(body).ToJson());

    /// <summary>这些请求在碰数据库之前就该被拒绝，所以不需要真的数据库。</summary>
    [Theory]
    [InlineData("""{"to":"b","text":"hi"}""", "pid required")]
    [InlineData("""{"pid":"a","text":"hi"}""", "to required")]
    [InlineData("""{"pid":"a","to":"A","text":"hi"}""", "不能给自己发私信")]
    [InlineData("""{"pid":"a","to":"b","text":" \n "}""", "消息不能为空")]
    public async Task Send_RejectsBadInput(string json, string error)
    {
        var result = await new MessageService(null!).SendAsync(Of(json), 1);
        Assert.Equal(400, result.Status);
        Assert.Contains(error, Encoding.UTF8.GetString(result.ToJson()));
    }

    [Fact]
    public async Task PollAndRead_RequirePlayer()
    {
        var service = new MessageService(null!);
        Assert.Equal(400, (await service.PollAsync(Of("{}"), 1)).Status);
        Assert.Equal(400, (await service.MarkReadAsync(Of("""{"pid":"a"}"""), 1)).Status);
    }

    [Fact]
    public void Responses_KeepClientFieldNames()
    {
        var message = Message.Of(new MessageRow { Id = 7, FromPid = "a", ToPid = "b", Text = "走起", Ts = 5, Read = true });
        Assert.Equal(
            """{"ok":true,"msgs":[{"id":7,"cid":"","from":"a","to":"b","n":"好友","m":"走起","ts":5,"read":true}],"maxId":7,"unread":{"Pid-A":2},"now":9}""",
            Json(new MessagesResponse(true, [message], 7, new Dictionary<string, long> { ["Pid-A"] = 2 }, 9)));
    }
}
