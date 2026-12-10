using System.Diagnostics;
using System.Globalization;
using Vigil.Api.Investigations;
using Vigil.Api.Tests.Support;
using Vigil.Simulation.Scenarios;

namespace Vigil.Api.Tests;

/// <summary>
/// Load smoke: 20 investigations run in parallel on scripted models, each watched by an SSE subscriber and
/// driven to closure through the API by an analyst. The latency of every live event, from its commit in PostgreSQL (the
/// moment the worker's append returned, on the host clock) to the moment the client parsed it, has a p95 under 500 ms;
/// every subscriber receives its whole log. Override the count with <c>VIGIL_LOAD_INVESTIGATIONS</c> to measure.
/// </summary>
public sealed class LoadSmokeTests(ApiWorld world, ITestOutputHelper output)
{
    private static readonly int Investigations =
        int.Parse(Environment.GetEnvironmentVariable("VIGIL_LOAD_INVESTIGATIONS") ?? "20", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Twenty_parallel_investigations_stream_with_a_p95_event_latency_under_500_ms()
    {
        var api = new ApiClient(world.Api.ClientFor());
        string[] scenarios = [SuspiciousLaptopScenario.Name, BenignAdminScriptScenario.Name, ContradictorySignalsScenario.Name, InsufficientIntelScenario.Name];
        var alerts = AllScenarios.Variants().ToDictionary(s => s.Name, s => s.Alert);
        var stopwatch = Stopwatch.StartNew();

        var runs = Enumerable.Range(0, Investigations).Select(async i =>
        {
            var scenario = scenarios[i % scenarios.Length];
            var id = $"inv-load-{i:00}-{Guid.NewGuid():N}"[..24];
            await api.CreateAsync(new CreateInvestigationRequest(scenario, alerts[scenario], id));
            var subscribedAt = DateTimeOffset.UtcNow;
            var subscriber = Task.Run(() => SubscribeAsync(api, id));
            var closed = await new ApiAnalyst(api).AttendAsync(id, TimeSpan.FromMinutes(5));
            return (closed, subscribedAt, events: await subscriber);
        }).ToList();
        var results = await Task.WhenAll(runs);
        stopwatch.Stop();

        results.Should().OnlyContain(r => r.closed.Status == "closed");
        List<double> latencies = [];
        foreach (var (closed, subscribedAt, events) in results)
        {
            var log = await world.Events.ReadAsync(closed.Id, cancellationToken: TestContext.Current.CancellationToken);
            events.Select(e => e.Envelope.Seq).Should().Equal(log.Select(e => e.Seq), "each subscriber receives its whole log");

            // Live events only: those committed after the subscriber connected (the backlog before it is replay).
            foreach (var (envelope, receivedAt) in events)
            {
                if (world.WorkerEvents.CommittedAt.TryGetValue(envelope.EventId, out var committedAt) && committedAt >= subscribedAt)
                {
                    latencies.Add((receivedAt - committedAt).TotalMilliseconds);
                }
            }
        }

        latencies.Sort();
        double Percentile(double p) => latencies[(int)Math.Ceiling(p * latencies.Count) - 1];
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"{Investigations} investigations, {results.Sum(r => r.events.Count)} events streamed ({latencies.Count} live) in {stopwatch.Elapsed.TotalSeconds:0.0} s; " +
            $"commit-to-client latency p50 {Percentile(0.5):0.0} ms, p95 {Percentile(0.95):0.0} ms, p99 {Percentile(0.99):0.0} ms, max {latencies[^1]:0.0} ms"));
        latencies.Should().HaveCountGreaterThan(50 * Investigations);
        Percentile(0.95).Should().BeLessThan(500);
    }

    private static async Task<List<(EventEnvelope Envelope, DateTimeOffset ReceivedAt)>> SubscribeAsync(ApiClient api, string id)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        List<(EventEnvelope, DateTimeOffset)> received = [];
        await foreach (var item in api.StreamAsync(id, cancellationToken: timeout.Token))
        {
            var now = DateTimeOffset.UtcNow;
            if (item.EventType != EventEnvelope.HeartbeatType)
            {
                received.Add((ApiClient.Envelope(item), now));
            }
        }

        return received;
    }
}
