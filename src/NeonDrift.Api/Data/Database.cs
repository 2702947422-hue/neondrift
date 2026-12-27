using System.Data;
using System.Net.Sockets;
using Dapper;
using MySqlConnector;

namespace NeonDrift.Api.Data;

/// <summary>
/// 数据库访问。约定：能在一次往返里做完的读写就拼成一条多语句命令，
/// 房间心跳这类高频接口的耗时基本等于往返次数 × 网络延迟。
/// </summary>
public sealed class Database(MySqlDataSource source)
{
    static Database() => DefaultTypeMap.MatchNamesWithUnderscores = true;

    public Task<int> ExecuteAsync(string sql, object? args = null) =>
        RunAsync(connection => connection.ExecuteAsync(sql, args));

    public Task<List<T>> QueryAsync<T>(string sql, object? args = null) =>
        RunAsync(async connection => (await connection.QueryAsync<T>(sql, args)).AsList());

    public Task<T?> QueryFirstOrDefaultAsync<T>(string sql, object? args = null) =>
        RunAsync(connection => connection.QueryFirstOrDefaultAsync<T>(sql, args));

    /// <summary>执行多语句命令，并按顺序读取其中的 SELECT 结果集。</summary>
    public Task<T> QueryMultipleAsync<T>(string sql, object? args, Func<SqlMapper.GridReader, Task<T>> read) =>
        RunAsync(async connection =>
        {
            await using var grid = await connection.QueryMultipleAsync(sql, args);
            return await read(grid);
        });

    /// <summary>在事务里执行；action 里没有调用 CommitAsync 就自动回滚。断线会整体重试，action 必须可重复执行。</summary>
    public Task<T> InTransactionAsync<T>(Func<MySqlConnection, MySqlTransaction, Task<T>> action) =>
        RunAsync(async connection =>
        {
            await using var transaction = await connection.BeginTransactionAsync();
            return await action(connection, transaction);
        });

    /// <summary>
    /// 数据库重启 / 主备切换后，池里会留下已断开的连接，要到使用时才会发现。
    /// 这种情况清空连接池并用新连接重试一次；本项目的写入都是幂等的（唯一键 / 覆盖式更新）。
    /// </summary>
    private async Task<T> RunAsync<T>(Func<MySqlConnection, Task<T>> action)
    {
        for (var retried = false; ; retried = true)
        {
            await using var connection = await source.OpenConnectionAsync();
            try
            {
                return await action(connection);
            }
            catch (Exception e) when (!retried && IsConnectionLost(e, connection))
            {
                await MySqlConnection.ClearPoolAsync(connection);
            }
        }
    }

    // 往死连接上写会直接冒出底层 socket 异常，读到断流则是 MySqlException
    private static bool IsConnectionLost(Exception e, MySqlConnection connection) =>
        e is SocketException or IOException || (e is MySqlException && connection.State != ConnectionState.Open);

    public Task PingAsync() => ExecuteAsync("SELECT 1");

    public static bool IsDuplicateKey(MySqlException e) => e.ErrorCode == MySqlErrorCode.DuplicateKeyEntry;

    public static string Describe(Exception e, int max = 200) => e.Message.Length > max ? e.Message[..max] : e.Message;

    /// <summary>
    /// 客户端上报的数值原样交给 MySQL 做范围检查：整数按 BIGINT 传，
    /// 超出安全整数的保持浮点（会被严格模式拒绝），非有限数传 NULL。
    /// </summary>
    public static object? Numeric(double value) =>
        !double.IsFinite(value) ? null
        : Math.Abs(value) <= 9007199254740991 && value == Math.Truncate(value) ? (long)value
        : value;
}
