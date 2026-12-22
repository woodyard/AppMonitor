using System.Collections.Generic;
using System.Linq;
using Arkimentum.AppMonitor.Configuration;

namespace Arkimentum.AppMonitor.Admin.ViewModels;

/// <summary>
/// The settings of a document that this build's <see cref="SettingsSchema"/> does not know, because a newer console or
/// server wrote them. The editor has no row for them, but it publishes the whole document, so leaving them out would
/// delete them for the organization: they are carried through unchanged instead.
/// </summary>
public static class UnknownSettings
{
    public static SortedDictionary<string, SettingValue> None => new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The values among <paramref name="values"/> that <paramref name="find"/> has no definition for.</summary>
    public static SortedDictionary<string, SettingValue> Of(IEnumerable<KeyValuePair<string, SettingValue>> values,
        Func<string, SettingDefinition?> find)
    {
        var unknown = None;
        foreach (var (name, value) in values)
        {
            if (find(name) is null) unknown[name] = value;
        }
        return unknown;
    }

    public static void AddTo(IDictionary<string, SettingValue> target, IReadOnlyDictionary<string, SettingValue> unknown)
    {
        foreach (var (name, value) in unknown) target[name] = value;
    }

    /// <summary>
    /// The document without its unknown settings, for validation: this build cannot judge them, and reporting them as
    /// problems would block every publish. The server validates the document against its own schema.
    /// </summary>
    public static SettingsDocument KnownPartOf(SettingsDocument document)
    {
        var known = new SettingsDocument { Description = document.Description };
        foreach (var (name, value) in document.Global.Where(v => SettingsSchema.FindGlobal(v.Key) is not null)) known.Global[name] = value;
        foreach (var (appId, values) in document.Apps)
        {
            var app = known.GetOrAddApp(appId);
            foreach (var (name, value) in values.Where(v => SettingsSchema.FindApp(v.Key) is not null)) app[name] = value;
        }
        return known;
    }
}
