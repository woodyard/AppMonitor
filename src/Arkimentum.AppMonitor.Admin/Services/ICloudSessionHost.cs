namespace Arkimentum.AppMonitor.Admin.Services;

/// <summary>
/// What <see cref="CloudSession"/> needs from the application around it. An interface so the session itself stays free of
/// WPF and of the registry, and its rules can be tested.
/// </summary>
public interface ICloudSessionHost
{
    /// <summary>The proxy the console should use, or null/empty for the system's own.</summary>
    string? ProxyUrl { get; }

    /// <summary>Remembers the server for the next start.</summary>
    void RememberServer(string serverUrl);

    /// <summary>Runs the action on the UI thread: at once when called there, queued otherwise.</summary>
    void OnUiThread(Action action);
}
