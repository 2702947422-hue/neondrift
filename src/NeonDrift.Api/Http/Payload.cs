using System.Text;
using System.Text.Json;

namespace NeonDrift.Api.Http;

/// <summary>请求体的只读视图：所有字段读取都带长度限制和默认值，业务层拿到的就是干净数据。</summary>
public readonly struct Payload(JsonElement root)
{
    public JsonElement this[string name] =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) ? v : default;

    /// <summary>字段存在且不为 null。</summary>
    public bool Has(string name) => this[name].ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    public bool Truthy(string name) => JsCoercion.Truthy(this[name]);

    /// <summary>去掉控制字符并截断；空值（含 0 / false / ""）用 fallback 代替。</summary>
    public string Text(string name, int max, string fallback = "") =>
        Clean(Truthy(name) ? JsCoercion.ToText(this[name]) : fallback, max);

    /// <summary>同 <see cref="Text"/>，但只有 null / 缺失才算空，0 和 false 会保留成文字。</summary>
    public string TextOrEmpty(string name, int max) => Clean(Has(name) ? JsCoercion.ToText(this[name]) : "", max);

    /// <summary>密码、密保答案：不清洗内容，只截断。</summary>
    public string Secret(string name, int max = 64) => Has(name) ? Cut(JsCoercion.ToText(this[name]), max) : "";

    /// <summary>玩家昵称，空白时用“车手”。</summary>
    public string PlayerName() => JsCoercion.Trim(Text("name", 16)) is { Length: > 0 } n ? n : Defaults.PlayerName;

    public string PlayerId() => Text("pid", 40);

    /// <summary>房号：大写字母 + 数字，最多取前 8 个字符。</summary>
    public string RoomCode(string name = "code") => AlphaNumeric(Text(name, 8));

    public string FriendCode(string name) => AlphaNumeric(Text(name, 12));

    /// <summary>不加处理的数值；缺失或无法解析时为 NaN。</summary>
    public double Number(string name) => JsCoercion.ToNumber(this[name]);

    /// <summary>限制在 [lo, hi]；不是有限数值时返回 fallback。</summary>
    public double Clamp(string name, double lo, double hi, double fallback)
    {
        var n = Number(name);
        return double.IsFinite(n) ? Math.Min(Math.Max(n, lo), hi) : fallback;
    }

    public int ClampInt(string name, int lo, int hi, int fallback) =>
        (int)JsCoercion.Round(Clamp(name, lo, hi, fallback));

    /// <summary>ID 列表：数组或逗号分隔的字符串，只保留安全字符。</summary>
    public List<string> Ids(string name, int max)
    {
        var e = this[name];
        IEnumerable<string> raw = e.ValueKind == JsonValueKind.Array
            ? e.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Null ? "" : JsCoercion.ToText(x))
            : (JsCoercion.Truthy(e) ? JsCoercion.ToText(e) : "").Split(',');

        return raw
            .Select(s => Cut(string.Concat(s.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')), 40))
            .Where(s => s.Length > 0)
            .Take(max)
            .ToList();
    }

    private static string AlphaNumeric(string s) =>
        string.Concat(s.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit));

    private static string Clean(string s, int max)
    {
        if (s.AsSpan().IndexOfAnyInRange('\0', '\u001f') >= 0) s = string.Concat(s.Where(c => c > '\u001f'));
        return Cut(s, max);
    }

    /// <summary>按 UTF-16 截断；被切开的 emoji 半个代理项替换成 U+FFFD，保证能写入 utf8mb4。</summary>
    private static string Cut(string s, int max)
    {
        if (s.Length > max) s = s[..max];
        foreach (var r in s.AsSpan().EnumerateRunes())
            if (r == Rune.ReplacementChar) return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(s));
        return s;
    }
}

public static class Defaults
{
    public const string PlayerName = "车手";
    public const string FriendName = "好友";
    public const string Track = "neon";
}
