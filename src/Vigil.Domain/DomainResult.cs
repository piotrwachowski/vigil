namespace Vigil.Domain;

/// <summary>A command the investigation accepted; <paramref name="Detail"/> describes what changed.</summary>
public sealed record Accepted(string Detail);

/// <summary>
/// A command the investigation refused; nothing changed. The reason is meant for the agent that issued the command
/// (state tools return it to the model as a tool error so it can correct itself).
/// </summary>
public sealed record Rejected(string Reason);

/// <summary>The outcome of a state command (C# 15 union: exhaustive switches, no default arm).</summary>
public union DomainResult(Accepted, Rejected);

public static class DomainResultExtensions
{
    public static bool IsAccepted(this DomainResult result) => result switch
    {
        Accepted => true,
        Rejected => false,
    };

    public static string Describe(this DomainResult result) => result switch
    {
        Accepted accepted => accepted.Detail,
        Rejected rejected => rejected.Reason,
    };
}
