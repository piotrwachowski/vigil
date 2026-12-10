namespace Vigil.Contracts;

/// <summary>
/// Workflow inputs that belong to an investigation. The worker's investigation-context interceptor reads these
/// from a workflow's input and hands them to every activity the workflow schedules, so tools know which
/// investigation and scenario they serve without the model passing them as arguments.
/// </summary>
public interface IInvestigationScoped
{
    string InvestigationId { get; }

    string Scenario { get; }
}

/// <summary>The investigation an activity runs for (header <see cref="HeaderName"/>).</summary>
public sealed record InvestigationScope(string InvestigationId, string Scenario)
{
    public const string HeaderName = "vigil-investigation";
}
