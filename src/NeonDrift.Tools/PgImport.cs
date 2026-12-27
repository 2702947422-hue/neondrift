using System.Text;
using System.Text.Json;
using MySqlConnector;

namespace NeonDrift.Tools;

/// <summary>
/// 把导出的 JSON 导入 MySQL。使用 INSERT IGNORE，可重复执行。
/// 账号密码和云存档无法从旧 REST 密钥导出，不在此列（见 README）。
/// </summary>
internal static class PgImport
{
    private const int BatchSize = 500;

    // 先房间后房间玩家：后者有外键
    private static readonly (string Name, string[] Columns)[] Tables =
    [
        ("lb_rooms", ["id", "track", "laps", "state", "host", "start_at", "created_at", "updated_at"]),
        ("lb_room_players", ["room", "pid", "name", "model", "color", "lap", "prog", "t_ms", "fin", "seen_at"]),
        ("lb_scores", ["track", "name", "total", "best", "drift", "model", "color", "ts", "season"]),
        ("lb_players", ["pid", "name", "code", "room", "seen_at"]),
        ("lb_friends", ["owner", "friend", "friend_name", "ts"]),
        ("lb_invites", ["id", "to_pid", "from_pid", "from_name", "code", "track", "ts", "seen"]),
    ];

    public static async Task<int> RunAsync(string path)
    {
        await using var file = File.OpenRead(path);
        using var document = await JsonDocument.ParseAsync(file);
        var root = document.RootElement.TryGetProperty("tables", out var tables) ? tables : document.RootElement;

        await using var connection = new MySqlConnection(new MySqlConnectionStringBuilder
        {
            Server = Env.Get("DB_HOST", "127.0.0.1"),
            Port = uint.Parse(Env.Get("DB_PORT", "3306")),
            UserID = Env.Get("DB_USER", "neondrift"),
            Password = Env.Get("DB_PASSWORD", ""),
            Database = Env.Get("DB_NAME", "neondrift"),
            AllowPublicKeyRetrieval = true,
        }.ConnectionString);
        await connection.OpenAsync();

        foreach (var (name, columns) in Tables)
        {
            var rows = root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().ToList() : [];
            var affected = 0;
            foreach (var batch in rows.Chunk(BatchSize)) affected += await InsertAsync(connection, name, columns, batch);
            Console.WriteLine($"{name}: 源 {rows.Count} 行，新写入 {affected} 行");
        }
        Console.WriteLine("导入完成");
        return 0;
    }

    private static async Task<int> InsertAsync(MySqlConnection connection, string table, string[] columns, JsonElement[] rows)
    {
        await using var command = connection.CreateCommand();
        var sql = new StringBuilder($"INSERT IGNORE INTO `{table}` ({string.Join(',', columns.Select(c => $"`{c}`"))}) VALUES ");
        for (var r = 0; r < rows.Length; r++)
        {
            sql.Append(r == 0 ? "(" : ",(");
            for (var c = 0; c < columns.Length; c++)
            {
                var parameter = $"@p{command.Parameters.Count}";
                sql.Append(c == 0 ? "" : ",").Append(parameter);
                command.Parameters.AddWithValue(parameter, rows[r].TryGetProperty(columns[c], out var v) ? ValueOf(v) : null);
            }
            sql.Append(')');
        }
        command.CommandText = sql.ToString();
        return await command.ExecuteNonQueryAsync();
    }

    private static object? ValueOf(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.Number => v.TryGetInt64(out var integer) ? integer : v.GetDouble(),
        JsonValueKind.String => v.GetString(),
        _ => v.GetRawText(),
    };
}
