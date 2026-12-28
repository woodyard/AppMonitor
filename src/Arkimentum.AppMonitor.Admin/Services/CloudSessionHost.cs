using System.Windows.Threading;

namespace Arkimentum.AppMonitor.Admin.Services;

/// <inheritdoc />
public sealed class CloudSessionHost(AdminPreferences preferences, Dispatcher dispatcher) : ICloudSessionHost
{
    public string? ProxyUrl => preferences.EffectiveSettings.ProxyUrl;

    public void RememberServer(string serverUrl) => preferences.Remember(serverUrl);

    public void OnUiThread(Action action)
    {
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }
}
