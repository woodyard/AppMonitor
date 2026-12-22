using System.Runtime.InteropServices;
using Arkimentum.AppMonitor.Install;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

public class CommandLineArgumentTests
{
    [Theory]
    [InlineData("7zip.7zip", "7zip.7zip")]
    [InlineData(@"C:\Temp\", @"C:\Temp\")]
    [InlineData("Some Source", "\"Some Source\"")]
    [InlineData(@"C:\Temp Folder\", "\"C:\\Temp Folder\\\\\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    [InlineData("", "\"\"")]
    public void Quotes_as_windows_reads_it(string value, string expected) =>
        Assert.Equal(expected, CommandLineArgument.Quote(value));

    [Theory]
    [InlineData("7zip.7zip")]
    [InlineData(@"C:\Temp Folder\")]
    [InlineData(@"C:\Temp Folder\\")]
    [InlineData("x\\\" --override y")]
    [InlineData("say \"hello world\"")]
    [InlineData(@"\\server\share name\file")]
    [InlineData("tab\there")]
    public void Windows_reads_back_exactly_one_argument(string value)
    {
        var pointer = CommandLineToArgvW("winget.exe " + CommandLineArgument.Quote(value) + " --exact", out var count);
        Assert.NotEqual(IntPtr.Zero, pointer);
        try
        {
            Assert.Equal(3, count);
            Assert.Equal(value, Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, IntPtr.Size)));
            Assert.Equal("--exact", Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, 2 * IntPtr.Size)));
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
}
