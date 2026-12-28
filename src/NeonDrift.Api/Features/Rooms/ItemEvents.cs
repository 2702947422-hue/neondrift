using System.Text.Json;
using NeonDrift.Api.Http;

namespace NeonDrift.Api.Features.Rooms;

/// <summary>
/// 道具赛里的一次动作：用了什么道具、谁被打中、哪个陷阱被踩掉。
/// 服务端只负责按顺序转发，含义由客户端解释；有没有打中，由被打的那一方自己判定。
/// </summary>
/// <param name="Seq">本局内递增的序号，客户端带着上次收到的最大值来取后面的。</param>
/// <param name="Pid">谁发出的。</param>
/// <param name="Id">发出者自己的编号，用来去掉重发的，也用来指代陷阱。</param>
/// <param name="At">服务器收到的时刻。</param>
/// <param name="K">动作代号。</param>
/// <param name="To">目标：车手 pid 或陷阱代号，可以为空。</param>
/// <param name="V">附带的数值，例如位置。</param>
public sealed record ItemEvent(long Seq, string Pid, int Id, long At, string K, string To, double[] V);

/// <param name="Ack">这位车手已经送达的最大编号，之前的不用再发。</param>
internal readonly record struct ItemExchange(int Ack, IReadOnlyList<ItemEvent> Events);

/// <summary>一局比赛的道具事件流水，由 <see cref="LiveRoom"/> 加锁后使用。</summary>
internal sealed class ItemLog
{
    public const int MaxPerRequest = 8;
    public const int MaxValues = 6;
    private const int Capacity = 200;

    private readonly List<ItemEvent> _events = [];
    private readonly Dictionary<string, int> _acks = new(StringComparer.OrdinalIgnoreCase);
    private long _seq;

    public void Clear()
    {
        _events.Clear();
        _acks.Clear();
    }

    public ItemExchange Exchange(string pid, IEnumerable<ItemEvent> sent, long since, long now)
    {
        var ack = _acks.GetValueOrDefault(pid);
        foreach (var e in sent)
        {
            if (e.Id <= ack) continue;   // 回包丢了，客户端重发的
            ack = e.Id;
            _events.Add(e with { Seq = ++_seq, Pid = pid, At = now });
        }
        _acks[pid] = ack;
        if (_events.Count > Capacity) _events.RemoveRange(0, _events.Count - Capacity);
        return new ItemExchange(ack, _events.FindAll(e => e.Seq > since && !string.Equals(e.Pid, pid, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>解析 [{ id, k, to, v }]；格式不对的条目直接丢掉。</summary>
    public static List<ItemEvent> Read(JsonElement value)
    {
        var list = new List<ItemEvent>();
        if (value.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in value.EnumerateArray().Take(MaxPerRequest))
        {
            var p = new Payload(item);
            var (id, kind) = (p.ClampInt("id", 0, int.MaxValue / 2, 0), p.Text("k", 12));
            if (id == 0 || kind.Length == 0 || ReadValues(p["v"]) is not { } values) continue;
            list.Add(new ItemEvent(0, "", id, 0, kind, p.Text("to", 48), values));
        }
        return list;
    }

    private static double[]? ReadValues(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) return [];
        if (value.GetArrayLength() > MaxValues) return null;
        var values = new double[value.GetArrayLength()];
        var i = 0;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var n) || !(Math.Abs(n) < 1e5)) return null;
            values[i++] = Math.Round(n, 5);
        }
        return values;
    }
}
