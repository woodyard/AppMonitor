using Arkimentum.AppMonitor.Providers;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>winget's tables with wide characters, and with headers in other languages.</summary>
public class WingetTableColumnsTests
{
    /// <summary>
    /// A table as winget prints it: each column as wide as its widest value plus a space, columns that are empty in every
    /// row left out, the rows' trailing padding trimmed. <paramref name="wide"/> lists the characters of two columns.
    /// </summary>
    private static string Table(string wide, params string[][] rows)
    {
        int Width(string s) => s.Length + s.Count(wide.Contains);
        var shown = Enumerable.Range(0, rows[0].Length).Where(c => rows.Skip(1).Any(r => r[c].Length > 0)).ToArray();
        var widths = shown.Select(c => rows.Max(r => Width(r[c])) + 1).ToArray();
        var lines = rows.Select(r => string.Concat(shown.Select((c, i) => r[c] + new string(' ', widths[i] - Width(r[c])))).TrimEnd()).ToList();
        lines.Insert(1, new string('-', widths.Sum() - 1));
        return string.Join("\r\n", lines) + "\r\n";
    }

    private static readonly string[] English = ["Name", "Id", "Version", "Available", "Source"];
    private static readonly string[] German = ["Name", "ID", "Version", "Verfügbar", "Quelle"];
    private static readonly string[] French = ["Nom", "ID", "Version", "Disponible", "Source"];
    private static readonly string[] Chinese = ["名称", "ID", "版本", "可用", "源"];

    [Fact]
    public void Wide_names_do_not_shift_the_columns()
    {
        var rows = WingetOutputParser.ParseListOutput(Table("微信企业版会议腾网易云音乐한글",
            English,
            ["微信", "Tencent.WeChat", "3.9.10", "3.9.12", "winget"],
            ["网易云音乐 for Windows", "NetEase.CloudMusic", "3.0.1", "", "winget"],
            ["한글 2024", "Hancom.Hwp", "13.0", "13.1", "winget"],
            ["Café – Ünïcode", "Vendor.Cafe", "1.0", "1.1", "winget"],
            ["Git", "Git.Git", "2.56.1", "", "winget"]));

        Assert.Equal(
        [
            new WingetRow("微信", "Tencent.WeChat", "3.9.10", "3.9.12", "winget"),
            new WingetRow("网易云音乐 for Windows", "NetEase.CloudMusic", "3.0.1", "", "winget"),
            new WingetRow("한글 2024", "Hancom.Hwp", "13.0", "13.1", "winget"),
            new WingetRow("Café – Ünïcode", "Vendor.Cafe", "1.0", "1.1", "winget"),
            new WingetRow("Git", "Git.Git", "2.56.1", "", "winget"),
        ], rows);
    }

    [Fact]
    public void An_emoji_counts_as_one_wide_character()
    {
        // The rocket is two UTF-16 units and two columns; the family is one grapheme of five code points, also two columns.
        const string output =
            "Name       Id         Version Source\r\n" +
            "------------------------------------\r\n" +
            "🚀 Rocket  Vendor.R   1.0     winget\r\n" +
            "👨‍👩‍👧 Family  Vendor.F   2.0     winget\r\n" +
            "Truncated… Vendor.T   3.0     winget\r\n";

        Assert.Equal(
        [
            new WingetRow("🚀 Rocket", "Vendor.R", "1.0", "", "winget"),
            new WingetRow("👨‍👩‍👧 Family", "Vendor.F", "2.0", "", "winget"),
            new WingetRow("Truncated…", "Vendor.T", "3.0", "", "winget"),
        ], WingetOutputParser.ParseListOutput(output));
    }

    public static TheoryData<string[]> Languages => new() { English, German, French, Chinese };

    [Theory]
    [MemberData(nameof(Languages))]
    public void Every_shape_of_the_table_is_read_in_any_language(string[] header)
    {
        WingetRow Read(string version, string available, string source) =>
            Assert.Single(WingetOutputParser.ParseListOutput(Table("名称版本可用源", header, ["App", "Vendor.App", version, available, source])));

        Assert.Equal(new WingetRow("App", "Vendor.App", "1.0", "2.0", "winget"), Read("1.0", "2.0", "winget"));
        Assert.Equal(new WingetRow("App", "Vendor.App", "1.0", "", "winget"), Read("1.0", "", "winget"));   // nothing to upgrade
        Assert.Equal(new WingetRow("App", "Vendor.App", "1.0", "v2.0", ""), Read("1.0", "v2.0", ""));       // --source winget
        Assert.Equal(new WingetRow("App", "Vendor.App", "1.0", "", ""), Read("1.0", "", ""));
    }

    [Fact]
    public void A_fourth_column_that_is_neither_versions_nor_sources_is_not_guessed()
    {
        var rows = WingetOutputParser.ParseListOutput(Table("",
            ["Name", "ID", "Version", "Etwas"],
            ["App", "Vendor.App", "1.0", "2.0"],
            ["Other", "Vendor.Other", "1.0", "winget"]));

        Assert.All(rows, r => Assert.Equal(("1.0", "", ""), (r.Version, r.Available, r.Source)));
    }

    [Theory]
    [InlineData('A', false)]
    [InlineData('é', false)]
    [InlineData('…', false)]
    [InlineData('｡', false)]   // halfwidth
    [InlineData('Ａ', true)]   // fullwidth
    [InlineData('版', true)]
    [InlineData('가', true)]
    [InlineData('ア', true)]
    public void Only_wide_and_fullwidth_characters_take_two_columns(char c, bool wide) => Assert.Equal(wide, DisplayLine.IsWide(c));
}
