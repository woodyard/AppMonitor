using System.Text;

namespace Arkimentum.AppMonitor.Install;

/// <summary>
/// Puts outside text into PowerShell source. PowerShell takes the typographic quotes for the plain ones, so doubling only
/// the ASCII quote leaves a way out of the string: a file name with U+2019 in it, sent by a web server, could run
/// commands as SYSTEM.
/// </summary>
public static class PowerShellLiteral
{
    /// <summary>The text between the quotes of a single-quoted string: every character PowerShell reads as a single quote is doubled. Pure.</summary>
    public static string EscapeSingleQuoted(string value)
    {
        var escaped = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B') escaped.Append(c);
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    /// <summary>
    /// The text between the quotes of a double-quoted string, taken literally: a backtick before the backtick itself, the
    /// dollar sign and every character PowerShell reads as a double quote. Pure.
    /// </summary>
    public static string EscapeDoubleQuoted(string value)
    {
        var escaped = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c is '`' or '$' or '"' or '\u201C' or '\u201D' or '\u201E') escaped.Append('`');
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    /// <summary><paramref name="value"/> as a single-quoted string, quotes included. Pure.</summary>
    public static string Quote(string value) => $"'{EscapeSingleQuoted(value)}'";

    /// <summary>
    /// <paramref name="value"/> for a comment: on one line, so it cannot continue as code on the next, and without the
    /// "#&gt;" that ends a block comment. Pure.
    /// </summary>
    public static string Comment(string value)
    {
        var line = new StringBuilder(value.Length);
        foreach (var c in value) line.Append(char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c);
        return line.ToString().Replace("#>", "# >", StringComparison.Ordinal);
    }
}
