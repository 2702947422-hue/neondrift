using System.Globalization;
using System.Text;
using System.Text.Json;

namespace NeonDrift.Api.Http;

/// <summary>
/// 已发布的客户端按 JavaScript 的弱类型规则和后端打交道（数字可能以字符串上传、
/// null 会被当成 0 等）。这里集中实现 String()/Number()/布尔 的转换语义，业务代码不再关心。
/// </summary>
internal static class JsCoercion
{
    public static bool Truthy(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.String => !e.ValueEquals(ReadOnlySpan<byte>.Empty),
        JsonValueKind.Number => e.GetDouble() != 0,
        _ => true,
    };

    public static string ToText(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Undefined => "undefined",
        JsonValueKind.Null => "null",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.String => StringOf(e),
        JsonValueKind.Number => NumberToText(e.GetDouble()),
        JsonValueKind.Array => string.Join(',', e.EnumerateArray()
            .Select(x => x.ValueKind == JsonValueKind.Null ? "" : ToText(x))),
        _ => "[object Object]",
    };

    public static double ToNumber(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.False => 0,
        JsonValueKind.True => 1,
        JsonValueKind.Number => e.GetDouble(),
        JsonValueKind.String => ParseNumber(StringOf(e)),
        JsonValueKind.Array => ParseNumber(ToText(e)),
        _ => double.NaN,
    };

    /// <summary>parseInt(value, 10)：取前导整数，取不到返回 null。</summary>
    public static double? ParseLeadingInt(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.Undefined) return null;
        var s = Trim(ToText(e)).AsSpan();
        var end = s.Length > 0 && s[0] is '+' or '-' ? 1 : 0;
        var digits = end;
        while (end < s.Length && char.IsAsciiDigit(s[end])) end++;
        return end == digits ? null : double.Parse(s[..end], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
    }

    /// <summary>Math.round：.5 一律朝正无穷取整。</summary>
    public static double Round(double v) => Math.Floor(v + 0.5);

    public static string Trim(string s)
    {
        int start = 0, end = s.Length;
        while (start < end && IsSpace(s[start])) start++;
        while (end > start && IsSpace(s[end - 1])) end--;
        return s[start..end];
    }

    /// <summary>JS 的空白字符集：比 .NET 多一个 BOM，少一个 NEL。</summary>
    public static bool IsSpace(char c) => c == '\uFEFF' || (c != '\u0085' && char.IsWhiteSpace(c));

    public static double ParseNumber(string raw)
    {
        var s = Trim(raw);
        if (s.Length == 0) return 0;
        if (s.Length > 2 && s[0] == '0')
        {
            var radix = char.ToLowerInvariant(s[1]) switch { 'x' => 16, 'o' => 8, 'b' => 2, _ => 0 };
            if (radix != 0) return ParseRadix(s.AsSpan(2), radix);
        }

        switch (s)
        {
            case "Infinity" or "+Infinity": return double.PositiveInfinity;
            case "-Infinity": return double.NegativeInfinity;
        }

        // 只放行十进制字面量字符，挡掉 .NET 额外接受的 "NaN"、"∞" 等写法
        foreach (var c in s)
            if (!char.IsAsciiDigit(c) && c is not ('+' or '-' or '.' or 'e' or 'E')) return double.NaN;

        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;
        return double.TryParse(s, style, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
    }

    private static double ParseRadix(ReadOnlySpan<char> digits, int radix)
    {
        double v = 0;
        foreach (var c in digits)
        {
            var d = char.IsAsciiHexDigit(c) ? Convert.ToInt32(c.ToString(), 16) : radix;
            if (d >= radix) return double.NaN;
            v = v * radix + d;
        }
        return v;
    }

    /// <summary>Number.prototype.toString()。</summary>
    public static string NumberToText(double v)
    {
        if (double.IsNaN(v)) return "NaN";
        if (double.IsInfinity(v)) return v > 0 ? "Infinity" : "-Infinity";
        if (v == 0) return "0";

        // "E16" 不保证最短，"R" 保证最短可还原；从中取出有效数字和指数，再按 JS 规则排版
        var r = Math.Abs(v).ToString("R", CultureInfo.InvariantCulture);
        var ePos = r.IndexOf('E');
        var exp = ePos < 0 ? 0 : int.Parse(r.AsSpan(ePos + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = ePos < 0 ? r : r[..ePos];
        var dot = mantissa.IndexOf('.');
        var intLen = dot < 0 ? mantissa.Length : dot;
        var all = mantissa.Replace(".", "");
        var digits = all.TrimStart('0');
        var point = intLen + exp - (all.Length - digits.Length); // 小数点位于第几位有效数字之后
        digits = digits.TrimEnd('0');
        var k = digits.Length;

        var sb = new StringBuilder(v < 0 ? "-" : "");
        if (point is > 0 and <= 21)
        {
            if (k <= point) sb.Append(digits).Append('0', point - k);
            else sb.Append(digits, 0, point).Append('.').Append(digits, point, k - point);
        }
        else if (point is > -6 and <= 0)
        {
            sb.Append("0.").Append('0', -point).Append(digits);
        }
        else
        {
            sb.Append(digits[0]);
            if (k > 1) sb.Append('.').Append(digits, 1, k - 1);
            sb.Append('e').Append(point > 0 ? '+' : '-').Append(Math.Abs(point - 1));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 客户端按 UTF-16 截断昵称时可能切开一个 emoji，发来 "\ud83d" 这种孤立代理项；
    /// JsonElement.GetString() 会抛异常，这里退回手工反转义。
    /// </summary>
    private static string StringOf(JsonElement e)
    {
        try { return e.GetString()!; }
        catch (InvalidOperationException) { return Unescape(e.GetRawText().AsSpan()[1..^1]); }
    }

    private static string Unescape(ReadOnlySpan<char> s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\') { sb.Append(s[i]); continue; }
            i++;
            switch (s[i])
            {
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    sb.Append((char)ushort.Parse(s.Slice(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                    i += 4;
                    break;
                default: sb.Append(s[i]); break;
            }
        }
        return sb.ToString();
    }
}
