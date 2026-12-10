using System.ComponentModel;
using System.Text.Json;
using Temporalio.Activities;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Telemetry;
using Vigil.Domain;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Interceptors;

namespace Vigil.Orchestration.Activities;

/// <summary>
/// Read-only tools over the investigation's shared artifacts (findings and evidence), for Forensics, Risk and their
/// sub-agents. Scoped to the current investigation by the scope header.
/// </summary>
public sealed class ArtifactToolActivities(VigilWorkerServices services)
{
    [Activity("Vigil.Tools.ListFindings")]
    [Description("Lists every agent's findings in this investigation so far, with the evidence ids they cite.")]
    public async Task<EvidenceList<FindingsRecord>> ListFindings()
    {
        var scope = InvestigationContext.Required;
        var artifacts = await services.Artifacts.ListAsync(
            scope.InvestigationId, [ArtifactKinds.Finding], ActivityExecutionContext.Current.CancellationToken);

        List<FindingsRecord> records = [.. artifacts.Select(artifact =>
        {
            var findings = JsonSerializer.Deserialize<SpecialistFindings>(artifact.Content, WorkflowEvents.Json)!;
            return new FindingsRecord(artifact.Id, findings.Agent, findings.Summary, findings.Observations, findings.Inferences, findings.Limitations);
        })];
        return EvidenceList.From(records);
    }

    [Activity("Vigil.Tools.GetEvidence")]
    [Description("Returns one piece of evidence by id (e.g. ev-net-001) with its source, collection time and an integrity check; evidence is null when the id is unknown.")]
    public async Task<EvidenceLookup> GetEvidence([Description("Evidence id, e.g. ev-net-001")] string evidenceId)
    {
        var scope = InvestigationContext.Required;
        var id = $"{scope.InvestigationId}/{evidenceId?.Trim()}";
        var evidence = (await services.Artifacts.ListAsync(
                scope.InvestigationId, [ArtifactKinds.Evidence], ActivityExecutionContext.Current.CancellationToken))
            .FirstOrDefault(artifact => artifact.Id == id);

        return new EvidenceLookup(evidence is null
            ? null
            : new EvidenceRecord(evidenceId!.Trim(), evidence.CreatedBy, evidence.Source, evidence.CreatedAt, evidence.Sha256,
                Evidence.Hash(evidence.Content) == evidence.Sha256, evidence.Content));
    }
}
