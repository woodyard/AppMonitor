using System.Text.RegularExpressions;

namespace Arkimentum.AppMonitor.Api.Services;

/// <summary>
/// Lenient version comparison for vendor version strings ("26.02.00.0", "153.0.8010.37", "v8.7.1", "1.2.3-beta", "2024.1").
/// Numeric segments compare numerically; textual segments compare ordinal-ignore-case. Missing trailing segments count as
/// zero ("1.2" == "1.2.0"). Text ranks below zero, so "1.2.3" &gt; "1.2.3-beta"; a single letter is a revision and ranks
/// between zero and one ("1.1.1" &lt; "1.1.1w" &lt; "1.1.1.1"), unless a hyphen precedes or a digit follows it ("3.13.0b1").
/// A label says nothing about the order and is left out: build metadata ("7.7.0+abc123") and a parenthesised suffix
/// ("9.0.1 (x64)"), unless it is a plain number ("21.0.5+11", "6.2.0 (46690)"), which is a segment like any other.
/// <para>
/// Ported from src/Arkimentum.AppMonitor.Core/Versioning/VersionComparer.cs so the inventory sorts and counts
/// versions exactly as the agent does. Change both: VersionComparerParityTests fails when the code differs.
/// </para>
/// </summary>
public static partial class VersionComparer
{
    [GeneratedRegex(@"\+[0-9]*[A-Za-z].*$|\s*\([^()]*[A-Za-z][^()]*\)\s*$")]
    private static partial Regex LabelRegex();

    /// <summary>Words that mark a pre-release without a hyphen before them, for <see cref="IsNewer"/>.</summary>
    private static readonly string[] PreReleaseWords = ["alpha", "beta", "rc", "pre", "preview", "prerelease", "dev", "nightly", "canary", "insider", "insiders"];

    [GeneratedRegex(@"(\d+|[A-Za-z]+)")]
    private static partial Regex TokenRegex();

    public static readonly IComparer<string?> Instance = Comparer<string?>.Create(Compare);

    /// <summary>
    /// Returns true when <paramref name="available"/> is strictly newer than <paramref name="installed"/>. When all that sets
    /// the installed version apart is a word that marks no pre-release ("9.0.1 x64", available "9.0.1"), it is not: every
    /// install would end at the same version again.
    /// </summary>
    public static bool IsNewer(string? available, string? installed)
    {
        if (string.IsNullOrWhiteSpace(available)) return false;
        if (IsUnknown(installed)) return true;
        if (Compare(available, installed) <= 0) return false;

        var (newer, current) = (Tokenize(Normalize(available)), Tokenize(Normalize(installed)));
        var at = 0;
        while (at < newer.Count && at < current.Count && newer[at].CompareTo(current[at]) == 0) at++;
        return !(at < current.Count && current[at] is { Text: not null, PreRelease: false, Revision: false } && newer.Skip(at).All(t => t.Number == 0));
    }

    public static bool IsUnknown(string? version) =>
        string.IsNullOrWhiteSpace(version) ||
        version.Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
        version.Trim().StartsWith('<') || version.Trim().StartsWith('>');

    public static string Normalize(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return string.Empty;
        var v = version.Trim();
        if (v.Length > 1 && (v[0] == 'v' || v[0] == 'V') && char.IsDigit(v[1])) v = v[1..];
        return v;
    }

    public static int Compare(string? a, string? b)
    {
        var na = Normalize(a);
        var nb = Normalize(b);
        if (na.Length == 0 && nb.Length == 0) return 0;
        if (na.Length == 0) return -1;
        if (nb.Length == 0) return 1;

        var ta = Tokenize(na);
        var tb = Tokenize(nb);
        var n = Math.Max(ta.Count, tb.Count);
        for (var i = 0; i < n; i++)
        {
            var x = i < ta.Count ? ta[i] : Token.Zero;
            var y = i < tb.Count ? tb[i] : Token.Zero;
            var c = x.CompareTo(y);
            if (c != 0) return c;
        }
        return 0;
    }

    private static List<Token> Tokenize(string v)
    {
        var plain = LabelRegex().Replace(v, string.Empty);
        if (plain.Length > 0) v = plain;
        var list = new List<Token>();
        foreach (Match m in TokenRegex().Matches(v))
        {
            var s = m.Value;
            if (char.IsDigit(s[0]))
            {
                // very long numerics (e.g. build timestamps) still compare numerically via decimal
                list.Add(decimal.TryParse(s, out var d) ? new Token(d, null) : new Token(null, s));
            }
            else
            {
                var afterHyphen = m.Index > 0 && v[m.Index - 1] == '-';
                var beforeDigit = m.Index + s.Length < v.Length && char.IsAsciiDigit(v[m.Index + s.Length]);
                list.Add(new Token(null, s,
                    // "3.13.0b1", but not "9.0.1 x64"
                    PreRelease: afterHyphen || PreReleaseWords.Contains(s, StringComparer.OrdinalIgnoreCase) || (s.Length == 1 && beforeDigit && s is not ("x" or "X")),
                    Revision: s.Length == 1 && !afterHyphen && !beforeDigit));
            }
        }
        return list;
    }

    private readonly record struct Token(decimal? Number, string? Text, bool PreRelease = false, bool Revision = false) : IComparable<Token>
    {
        public static readonly Token Zero = new(0, null);

        public int CompareTo(Token other)
        {
            if (Number is { } n && other.Number is { } m) return n.CompareTo(m);
            // One order over all tokens, with a missing segment as zero, so that sorting stays consistent.
            var c = Rank.CompareTo(other.Rank);
            return c != 0 ? c : string.Compare(Text, other.Text, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Text, zero, a revision letter, any other number.</summary>
        private int Rank => Number is { } n ? n == 0 ? 1 : 3 : Revision ? 2 : 0;
    }
}
