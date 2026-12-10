using System.Runtime.CompilerServices;
using System.Text.Json;
using CsCheck;
using Vigil.Api.Investigations;
using Vigil.Api.Tests.Support;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Contracts.Projections;
using Vigil.Simulation.Scenarios;

namespace Vigil.Api.Tests;

/// <summary>
/// Projection determinism, property-based over recorded runs: for every recorded investigation log, a
/// projection folded live (in arbitrary chunks, its state serialized and restored between chunks as a cache would, with
/// duplicate deliveries) equals the projection rebuilt from the full log. The recordings are real runs through the API
/// (scripted models, PostgreSQL), re-recorded with <c>VIGIL_RECORD_EVENTS=1</c>.
/// </summary>
public sealed class ProjectionDeterminismTests(ApiWorld world)
{
    public const string RecordVariable = "VIGIL_RECORD_EVENTS";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static TheoryData<string> Recordings() => [.. RecordingFiles()];

    private static string[] RecordingFiles() =>
        [.. Directory.GetFiles(RecordingsDirectory(), "*.events.json").Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

    [Theory]
    [MemberData(nameof(Recordings))]
    public void A_live_projection_equals_the_projection_rebuilt_from_the_full_log(string recording)
    {
        var (id, events) = Load(recording);
        var rebuilt = Serialize(InvestigationProjector.Fold(id, events));

        // Cut points, plus events delivered twice (a reconnect, a retried page): the fold skips what it has seen.
        var plans = Gen.Select(Gen.Int[0, events.Count].Array[0, 12], Gen.Int[0, Math.Max(0, events.Count - 1)].Array[0, 6]);
        plans.Sample((cuts, duplicates) =>
        {
            var state = InvestigationProjection.Empty(id);
            var start = 0;
            foreach (var cut in cuts.Order().Append(events.Count))
            {
                foreach (var stored in Enumerable.Range(start, Math.Max(0, cut - start)).SelectMany(i => duplicates.Contains(i) ? new[] { events[i], events[i] } : [events[i]]))
                {
                    state = InvestigationProjector.Apply(state, stored);
                }

                start = Math.Max(start, cut);
                state = JsonSerializer.Deserialize<InvestigationProjection>(JsonSerializer.Serialize(state, Json), Json)!;
            }

            Serialize(state).Should().Be(rebuilt);
        }, iter: 200);
    }

    [Fact]
    public void The_recordings_cover_the_human_in_the_loop_and_every_outcome()
    {
        var finals = RecordingFiles().Select(Load).Select(r => InvestigationProjector.Fold(r.Id, r.Events)).ToList();

        finals.Should().HaveCountGreaterThanOrEqualTo(4);
        finals.Should().OnlyContain(p => p.Status == InvestigationStatuses.Closed && p.Pending.Count == 0);
        finals.Select(p => p.Report!.Classification).Should().Contain(["true_positive", "false_positive"]);
        finals.SelectMany(p => p.Actions).Select(a => a.Status).Should().Contain(["executed", "rejected"]);
        finals.Should().Contain(p => p.PreviousReports.Count > 0, "a report was sent back once");
        finals.SelectMany(p => p.Graph.Nodes).Select(n => n.Kind).Distinct().Should().BeEquivalentTo(["manager", "specialist", "subagent"]);
    }

    /// <summary>
    /// The fold of each recording, as the API serves it, is recorded next to it (<c>*.projection.json</c>). The UI's
    /// TypeScript reducer (<c>web/vigil-ui/src/investigation/projector.ts</c>) must fold the same events to the same
    /// state, so the two reducers cannot drift apart. Re-record with <c>VIGIL_UPDATE_SNAPSHOTS=1</c> and review the diff.
    /// </summary>
    [Theory]
    [MemberData(nameof(Recordings))]
    public async Task The_fold_of_each_recording_matches_the_projection_shared_with_the_UI(string recording)
    {
        var (id, events) = Load(recording);
        var actual = JsonSerializer.Serialize(InvestigationProjector.Fold(id, events), Indented).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        var path = Path.Combine(RecordingsDirectory(), recording.Replace(".events.json", ".projection.json", StringComparison.Ordinal));

        if (Environment.GetEnvironmentVariable(OpenApiContractTests.UpdateVariable) == "1")
        {
            await File.WriteAllTextAsync(path, actual, TestContext.Current.CancellationToken);
            return;
        }

        File.Exists(path).Should().BeTrue($"record the projections with {OpenApiContractTests.UpdateVariable}=1");
        var expected = (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).Replace("\r\n", "\n", StringComparison.Ordinal);
        actual.Should().Be(expected, $"the projection changed; if intended, re-record with {OpenApiContractTests.UpdateVariable}=1 and update the UI reducer");
    }

    /// <summary>Re-records the logs: real runs through the API. Only with <c>VIGIL_RECORD_EVENTS=1</c>.</summary>
    [Fact]
    public async Task Record_the_runs()
    {
        if (Environment.GetEnvironmentVariable(RecordVariable) != "1")
        {
            return;
        }

        var api = new ApiClient(world.Api.ClientFor("alice@soc.example"));
        var runs = new (string Name, string Scenario, string Alert, ApiAnalyst Analyst)[]
        {
            ("true-positive-mixed-decisions-request-more", SuspiciousLaptopScenario.Name, SuspiciousLaptopScenario.Alert, new ApiAnalyst(api)
            {
                Approve = action => action.Kind != ResponseActions.DisableAccount,
                Review = task => task.Id == "report-1" ? (ReviewVerdicts.RequestMore, "Check other hosts.") : (ReviewVerdicts.Accept, null),
            }),
            ("benign", BenignAdminScriptScenario.Name, BenignAdminScriptScenario.Alert, new ApiAnalyst(api)),
            ("contradictory-signals", ContradictorySignalsScenario.Name, ContradictorySignalsScenario.Alert, new ApiAnalyst(api)),
            ("insufficient-intel-reject-all", InsufficientIntelScenario.Name, InsufficientIntelScenario.Alert, new ApiAnalyst(api) { Approve = _ => false }),
        };

        foreach (var (name, scenario, alert, analyst) in runs)
        {
            var id = $"rec-{name}";
            await api.CreateAsync(new CreateInvestigationRequest(scenario, alert, $"{id}-{Guid.NewGuid():N}"[..Math.Min(64, id.Length + 9)]));
        }

        foreach (var (name, scenario, alert, analyst) in runs)
        {
            var summary = (await api.ListAsync()).Single(s => s.Id.StartsWith($"rec-{name}-", StringComparison.Ordinal));
            await analyst.AttendAsync(summary.Id);
            var events = await world.Events.ReadAsync(summary.Id, cancellationToken: TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(RecordingsDirectory(), $"{name}.events.json"),
                JsonSerializer.Serialize(new Recording(summary.Id, events), Json), TestContext.Current.CancellationToken);
        }
    }

    private static (string Id, IReadOnlyList<StoredEvent> Events) Load(string file)
    {
        var recording = JsonSerializer.Deserialize<Recording>(File.ReadAllText(Path.Combine(RecordingsDirectory(), file)), Json)!;
        return (recording.InvestigationId, recording.Events);
    }

    private static string Serialize(InvestigationProjection projection) => JsonSerializer.Serialize(projection, Json);

    private static string RecordingsDirectory([CallerFilePath] string caller = "") => Path.Combine(Path.GetDirectoryName(caller)!, "Recordings");

    private sealed record Recording(string InvestigationId, IReadOnlyList<StoredEvent> Events);
}
