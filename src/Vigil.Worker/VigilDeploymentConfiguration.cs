using Vigil.Orchestration;

namespace Vigil.Worker;

/// <summary>
/// Reads the worker's deployment version from <c>Vigil:Worker:Deployment:{Name,BuildId}</c>. Without a build
/// id the workers run unversioned (development, tests); with one they run as that version of the deployment (default
/// name <see cref="VigilDeployment.DefaultName"/>), and an operator makes it current with
/// <c>scripts/worker-version.ps1</c>.
/// </summary>
public static class VigilDeploymentConfiguration
{
    public const string Section = "Vigil:Worker:Deployment";

    public static VigilDeployment? FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(Section);
        if (string.IsNullOrWhiteSpace(section["BuildId"]))
        {
            return null;
        }

        var deployment = new VigilDeployment(section["Name"] ?? VigilDeployment.DefaultName, section["BuildId"]!);
        _ = deployment.Options(); // fail at startup on an invalid name
        return deployment;
    }
}
