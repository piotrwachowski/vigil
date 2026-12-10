using Aspire.Hosting.Docker.Resources;

namespace Vigil.AppHost;

/// <summary>
/// Full-Docker mode publishes host ports for the API, the Temporal UI and the Aspire dashboard. Docker binds a bare
/// <c>"8080"</c> port entry to every host interface, which would expose the unauthenticated Temporal UI (it can start,
/// signal and terminate workflows) and the not-yet-authenticated API to the local network. Vigil runs only on this
/// machine, so every published port is bound to loopback with a random host port (<c>127.0.0.1::8080</c>).
/// </summary>
internal static class LoopbackPorts
{
    private const string Loopback = "127.0.0.1";

    public static void Apply(ComposeFile composeFile)
    {
        ArgumentNullException.ThrowIfNull(composeFile);

        foreach (var service in composeFile.Services.Values)
        {
            for (var i = 0; i < service.Ports.Count; i++)
            {
                service.Ports[i] = BindToLoopback(service.Ports[i]);
            }
        }
    }

    /// <summary>
    /// <c>"8080"</c> becomes <c>"127.0.0.1::8080"</c> and <c>"9000:8080"</c> becomes <c>"127.0.0.1:9000:8080"</c>;
    /// entries that already name a host IP are left alone.
    /// </summary>
    internal static string BindToLoopback(string port) => port.Split(':').Length switch
    {
        1 => $"{Loopback}::{port}",
        2 => $"{Loopback}:{port}",
        _ => port,
    };
}
