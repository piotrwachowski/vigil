using System.Text.Json;
using Vigil.Agents;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Tests.Support;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// A query that matches nothing is evidence too ("no reputation data for that IP"), stored under a deterministic id the
/// model can cite. Without it, an investigation with no telemetry could never ground a finding, so neither Forensics nor
/// Risk could complete and not even an "inconclusive" report would be possible.
/// </summary>
public sealed class NegativeEvidenceTests(TemporalServerFixture server)
{
    private const string UnknownIp = "198.18.0.9";

    [Fact]
    public async Task A_query_without_matches_returns_citable_evidence_that_grounds_a_finding()
    {
        var noMatch = SecurityDataActivities.NoMatchEvidenceId("lookup_indicator", UnknownIp);
        const string Invented = "ev-none-lookup-indicator-000000000000";
        var models = new ScriptedModels()
            .On(AgentDefinitions.SocManager,
                Reply.ToolCall("delegate_to_threat_intel", new { task = $"Assess {UnknownIp}." }),
                Reply.Text("Done."))
            .On(AgentDefinitions.ThreatIntel,
                Reply.ToolCall(ToolNames.LookupIndicator, new { indicator = UnknownIp }),
                Reply.Findings($"No reputation data exists for {UnknownIp}.", noMatch, Invented));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var outcome = await (await harness.StartInvestigationAsync("Outbound connection to an unknown IP.")).GetResultAsync();

            var lookup = JsonElement.Parse(models.Calls.Single(c => c.Agent == AgentDefinitions.ThreatIntel && c.Turn == 1)
                .ToolResults.Single().Result!.ToString()!);
            lookup.GetProperty("total").GetInt32().Should().Be(0);
            lookup.GetProperty("noMatchEvidence").GetString().Should().Be(noMatch);

            outcome.State!.Tasks.Should().ContainSingle().Which.Status.Should().Be("Completed");
            outcome.State.Findings.Should().NotBeEmpty()
                .And.OnlyContain(f => f.Evidence.SequenceEqual(new[] { noMatch }), "only the stored negative result grounds them; an invented id does not");
        });
    }
}
