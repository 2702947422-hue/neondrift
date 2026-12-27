using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NeonDrift.Tools;

/// <summary>从腾讯云 CloudBase PostgreSQL 的 PostgREST 接口分页导出业务表。</summary>
internal static class PgExport
{
    private const int PageSize = 1000;
    private static readonly string[] Tables = ["lb_scores", "lb_rooms", "lb_room_players", "lb_players", "lb_friends", "lb_invites"];

    public static async Task<int> RunAsync(string output)
    {
        var envId = Env.Get("CB_ENV_ID", "realistic-quelea-d5ex4dk9ff7c89e");
        var key = Env.Get("CB_PUBLISHABLE_KEY", "");
        if (key.Length == 0) throw new InvalidOperationException("缺少环境变量 CB_PUBLISHABLE_KEY");

        using var http = new HttpClient { BaseAddress = new Uri($"https://{envId}.api.tcloudbasegateway.com/v1/rdb/rest/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

        var tables = new Dictionary<string, List<JsonElement>>();
        foreach (var table in Tables)
        {
            var rows = tables[table] = [];
            for (var offset = 0; ; offset += PageSize)
            {
                using var response = await http.GetAsync($"{table}?select=*&limit={PageSize}&offset={offset}");
                var text = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"{table} 导出失败 HTTP {(int)response.StatusCode}: {text[..Math.Min(300, text.Length)]}");

                var page = JsonSerializer.Deserialize<List<JsonElement>>(text) ?? [];
                rows.AddRange(page);
                if (page.Count < PageSize) break;
            }
            Console.WriteLine($"{table}: {rows.Count} 行");
        }

        await using var file = File.Create(output);
        await JsonSerializer.SerializeAsync(file, new { exportedAt = DateTime.UtcNow, envId, tables },
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Console.WriteLine($"导出完成：{output}");
        return 0;
    }
}
