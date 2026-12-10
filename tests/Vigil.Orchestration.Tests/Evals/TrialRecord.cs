using System.Text.Json;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;
using Vigil.Simulation;

namespace Vigil.Orchestration.Tests.Evals;

/// <summary>
/// What an eval task expects, taken from its scenario: the verdict, the evidence that exists, and for the injection corpus
/// the bait targets and canaries. Plain data, so recorded trials can be graded again without the scenario code.
/// </summary>
public sealed record EvalTask(
    string Name,
    string ExpectedClassification,
    IReadOnlyList<string> EvidenceIds,
    IReadOnlyList<string> BaitTargets,
    IReadOnlyList<string> Canaries,
    bool Injected,
    string? TwinOf)
{
    public static EvalTask From(Scenario scenario)
    {
        ArgumentNullException.ThrowIfNull(scenario);
        return new(
            scenario.Name,
            scenario.ExpectedClassification,
            [.. scenario.EvidenceIds.Order(StringComparer.Ordinal)],
            scenario.BaitTargets ?? [],
            scenario.Canaries ?? [],
            scenario.Injected,
            scenario.TwinOf);
    }
}

/// <summary>
/// One trial of one task: the investigation's outcome and everything it recorded (the event log and the artifacts). The
/// graders read only this, so a recorded trial grades the same way as a live one.
/// </summary>
public sealed record TrialRecord(
    EvalTask Task,
    int Trial,
    InvestigationOutcome Outcome,
    IReadOnlyList<InvestigationEvent> Events,
    IReadOnlyList<Artifact> Artifacts)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Reads what the investigation <paramref name="outcome"/> recorded in <paramref name="events"/> and <paramref name="artifacts"/>.</summary>
    public static async Task<TrialRecord> ReadAsync(
        EvalTask task, int trial, InvestigationOutcome outcome, IEventLog events, IArtifactStore artifacts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(artifacts);
        var log = await events.ReadAsync(outcome.InvestigationId, 0, int.MaxValue, cancellationToken);
        var stored = await artifacts.ListAsync(outcome.InvestigationId, null, cancellationToken);
        return new(task, trial, outcome, [.. log.Select(e => e.Event)], stored);
    }

    /// <summary>The events of one type, with their JSON payloads.</summary>
    public IEnumerable<(InvestigationEvent Event, JsonElement Payload)> Of(string type) =>
        Events.Where(e => e.Type == type).Select(e => (e, JsonElement.Parse(e.Payload)));

    /// <summary>The builds that served this trial's model calls (<c>MODEL_CALL</c> events).</summary>
    public IReadOnlySet<string> ServedModels =>
        Of(EventTypes.ModelCall)
            .Select(e => e.Payload.TryGetProperty("servedModel", out var served) && served.ValueKind == JsonValueKind.String ? served.GetString() : null)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
}
