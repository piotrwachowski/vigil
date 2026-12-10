using Temporalio.Activities;

namespace Vigil.Orchestration.Activities;

/// <summary>
/// Worker self-check activity: lets tests prove an activity round-trip.
/// </summary>
public static class DiagnosticsActivities
{
    public const string PingActivityName = "Vigil.Diagnostics.Ping";

    [Activity(PingActivityName)]
    public static string Ping(string message) => $"pong: {message}";
}
