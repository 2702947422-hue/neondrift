using System.Globalization;

namespace NeonDrift.Api.Http;

/// <summary>昵称排序，对应旧版的 String.prototype.localeCompare。</summary>
internal static class DisplayName
{
    private static readonly CompareInfo Collation = CultureInfo.GetCultureInfo("en-US").CompareInfo;

    public static int Compare(string a, string b) => Collation.Compare(a, b);

    public static readonly IComparer<string> Comparer = Comparer<string>.Create(Compare);
}
