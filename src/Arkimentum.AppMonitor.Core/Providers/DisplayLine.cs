using System.Globalization;
using System.Text;

namespace Arkimentum.AppMonitor.Providers;

/// <summary>
/// A line of a console table by display column. winget pads its columns to a display width, in which a Chinese, Japanese or
/// Korean character and most emoji take two columns, so a column's position is no character offset in a line with such text.
/// Counted as winget counts it: every grapheme takes two columns when its first code point is East Asian Wide or
/// Fullwidth, else one.
/// </summary>
internal readonly struct DisplayLine
{
    private readonly string _line;
    private readonly int[]? _offsets;   // display column -> character offset, one more than there are columns; null = identical

    public DisplayLine(string line)
    {
        _line = line;
        Columns = line;
        if (line.All(char.IsAscii)) return;

        var columns = new StringBuilder(line.Length + 8);
        var offsets = new List<int>(line.Length + 8);
        for (var i = 0; i < line.Length;)
        {
            var length = StringInfo.GetNextTextElementLength(line, i);
            var width = Rune.TryGetRuneAt(line, i, out var rune) && IsWide(rune.Value) ? 2 : 1;
            for (var c = 0; c < width; c++)
            {
                columns.Append(line[i] == ' ' ? ' ' : 'x');
                offsets.Add(i);
            }
            i += length;
        }
        offsets.Add(line.Length);
        Columns = columns.ToString();
        _offsets = [.. offsets];
    }

    /// <summary>One character per display column: a space where the line has one. Only good for finding positions.</summary>
    public string Columns { get; }

    /// <summary>The text between two display columns.</summary>
    public string Slice(int start, int end) => _offsets is null ? _line[start..end] : _line[_offsets[start].._offsets[end]];

    /// <summary>Whether Unicode's East Asian Width of the code point is Wide or Fullwidth.</summary>
    internal static bool IsWide(int codePoint)
    {
        if (codePoint < WideRanges[0].First) return false;
        foreach (var (first, last) in WideRanges)
        {
            if (codePoint < first) return false;
            if (codePoint <= last) return true;
        }
        return false;
    }

    // EastAsianWidth.txt, classes W and F; unassigned gaps inside a script's blocks are not cut out.
    private static readonly (int First, int Last)[] WideRanges =
    [
        (0x1100, 0x115F), (0x231A, 0x231B), (0x2329, 0x232A), (0x23E9, 0x23EC), (0x23F0, 0x23F0), (0x23F3, 0x23F3),
        (0x25FD, 0x25FE), (0x2614, 0x2615), (0x2648, 0x2653), (0x267F, 0x267F), (0x2693, 0x2693), (0x26A1, 0x26A1),
        (0x26AA, 0x26AB), (0x26BD, 0x26BE), (0x26C4, 0x26C5), (0x26CE, 0x26CE), (0x26D4, 0x26D4), (0x26EA, 0x26EA),
        (0x26F2, 0x26F3), (0x26F5, 0x26F5), (0x26FA, 0x26FA), (0x26FD, 0x26FD), (0x2705, 0x2705), (0x270A, 0x270B),
        (0x2728, 0x2728), (0x274C, 0x274C), (0x274E, 0x274E), (0x2753, 0x2755), (0x2757, 0x2757), (0x2795, 0x2797),
        (0x27B0, 0x27B0), (0x27BF, 0x27BF), (0x2B1B, 0x2B1C), (0x2B50, 0x2B50), (0x2B55, 0x2B55), (0x2E80, 0x303E),
        (0x3041, 0x4DBF), (0x4E00, 0xA4CF), (0xA960, 0xA97C), (0xAC00, 0xD7A3), (0xF900, 0xFAFF), (0xFE10, 0xFE19),
        (0xFE30, 0xFE6B), (0xFF01, 0xFF60), (0xFFE0, 0xFFE6), (0x16FE0, 0x18DFF), (0x1AFF0, 0x1B2FF), (0x1F004, 0x1F004),
        (0x1F0CF, 0x1F0CF), (0x1F18E, 0x1F18E), (0x1F191, 0x1F19A), (0x1F200, 0x1F265), (0x1F300, 0x1F320), (0x1F32D, 0x1F335),
        (0x1F337, 0x1F37C), (0x1F37E, 0x1F393), (0x1F3A0, 0x1F3CA), (0x1F3CF, 0x1F3D3), (0x1F3E0, 0x1F3F0), (0x1F3F4, 0x1F3F4),
        (0x1F3F8, 0x1F43E), (0x1F440, 0x1F440), (0x1F442, 0x1F4FC), (0x1F4FF, 0x1F53D), (0x1F54B, 0x1F54E), (0x1F550, 0x1F567),
        (0x1F57A, 0x1F57A), (0x1F595, 0x1F596), (0x1F5A4, 0x1F5A4), (0x1F5FB, 0x1F64F), (0x1F680, 0x1F6C5), (0x1F6CC, 0x1F6CC),
        (0x1F6D0, 0x1F6D2), (0x1F6D5, 0x1F6D7), (0x1F6DC, 0x1F6DF), (0x1F6EB, 0x1F6EC), (0x1F6F4, 0x1F6FC), (0x1F7E0, 0x1F7EB),
        (0x1F7F0, 0x1F7F0), (0x1F90C, 0x1F93A), (0x1F93C, 0x1F945), (0x1F947, 0x1F9FF), (0x1FA70, 0x1FAFF), (0x20000, 0x3FFFD),
    ];
}
