using System.Text.Json;
using Arkimentum.AppMonitor.Api.Contracts;
using Arkimentum.AppMonitor.Web.Editing;
using Xunit;

namespace Arkimentum.AppMonitor.Web.Tests;

/// <summary>Settings a newer console wrote survive an edit made in this one.</summary>
public sealed class UnknownSettingsTests
{
    private const string Json = """
        {"global":{"ScanIntervalMinutes":60,"FutureGlobal":"x"},
         "apps":{"chrome":{"Enabled":true,"FutureSetting":7}}}
        """;

    private static SettingsDocument Document(string json = Json) => JsonSerializer.Deserialize<SettingsDocument>(json, CloudJson.Options)!;

    private static ConfigDocumentEditor Editor(string json = Json)
    {
        var editor = new ConfigDocumentEditor(_ => null);
        editor.Load(Document(json));
        return editor;
    }

    [Fact]
    public void A_loaded_document_with_unknown_settings_is_not_dirty_and_has_no_problem_with_them()
    {
        var editor = Editor();
        Assert.False(editor.IsDirty);
        Assert.DoesNotContain(editor.Problems, p => p.Contains("Future"));
    }

    [Fact]
    public void They_are_published_with_an_edit()
    {
        var editor = Editor();
        editor.Apps[0].Row("WingetId").IsOverridden = true;
        editor.Apps[0].Row("WingetId").TextValue = "Google.Chrome";
        editor.GlobalRows.Single(r => r.Name == "ScanIntervalMinutes").TextValue = "90";
        Assert.True(editor.CanPublish);
        var document = editor.ToDocument();
        Assert.Equal("x", document.Global["FutureGlobal"].ToString());
        Assert.Equal("7", document.Apps["chrome"]["FutureSetting"].ToString());
        Assert.Equal("90", document.Global["ScanIntervalMinutes"].ToString());
    }

    [Fact]
    public void They_follow_the_document_through_restore_duplicate_and_discard()
    {
        var editor = Editor();
        Assert.True(editor.Duplicate(editor.Apps[0], "copy").ToValues().ContainsKey("FutureSetting"));
        editor.LoadPending(Document("""{"global":{"FutureGlobal":"older"},"apps":{}}"""));
        Assert.True(editor.IsDirty);
        Assert.Equal("older", editor.ToDocument().Global["FutureGlobal"].ToString());
        editor.Discard();
        Assert.False(editor.IsDirty);
        Assert.Equal("x", editor.ToDocument().Global["FutureGlobal"].ToString());
    }

    [Fact]
    public void Empty_values_read_as_not_set()
    {
        var editor = Editor("""{"global":{"LogLevel":null},"apps":{"chrome":{"Enabled":true,"Mandatory":null},"gone":null}}""");
        Assert.False(editor.IsDirty);
        Assert.False(editor.GlobalRows.Single(r => r.Name == "LogLevel").IsOverridden);
        Assert.Equal("chrome", Assert.Single(editor.Apps).AppId);
    }
}
