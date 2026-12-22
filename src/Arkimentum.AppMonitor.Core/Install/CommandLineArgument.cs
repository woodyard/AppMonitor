using System.Text;

namespace Arkimentum.AppMonitor.Install;

/// <summary>Quotes one argument of a Windows command line, by the rules CommandLineToArgvW and the C runtime read it back with.</summary>
internal static class CommandLineArgument
{
    /// <summary>
    /// <paramref name="value"/> as one argument: unchanged when it has no whitespace and no double quote, otherwise in
    /// double quotes. Backslashes are literal unless they stand in front of a double quote - also the closing one, so
    /// "C:\Temp Folder\" needs its last backslash doubled - and a quote in the value is written as \". Pure.
    /// </summary>
    public static string Quote(string value)
    {
        if (value.Length > 0 && value.IndexOfAny([' ', '\t', '\r', '\n', '\v', '"']) < 0) return value;

        var quoted = new StringBuilder(value.Length + 2).Append('"');
        var backslashes = 0;
        foreach (var c in value)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') quoted.Append('\\', backslashes * 2 + 1);
            else quoted.Append('\\', backslashes);
            backslashes = 0;
            quoted.Append(c);
        }
        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }
}
