using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Orchestration.Tests.Support;
using Vigil.Worker.Models;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Every model call is recorded with its token counts, the model build that served it and a cost frozen
/// from the price table, through the worker host's live client pipeline against a fake OpenAI-compatible provider that
/// answers like LiteLLM in front of Azure (headers name the build) or like OpenAI itself (the body names the build).
/// Also the token and cost metrics and the chat span's attributes.
/// </summary>
public sealed class ModelUsageTests(TemporalServerFixture server)
{
    private const string ServedModel = "gpt-chat-latest-2026-05-05";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private const string OpenAiBuild = "gpt-5.4-2026-03-05";

    private static readonly ModelPricing Pricing = new("test-prices-1", "USD",
    [
        new ModelPrice(@"^gpt-chat-latest(-\d{4}-\d{2}-\d{2})?$", InputPerMillion: 5m, CachedInputPerMillion: 0.5m, OutputPerMillion: 30m),
        new ModelPrice(@"^gpt-5\.4(-\d{4}-\d{2}-\d{2})?$", InputPerMillion: 2.5m, CachedInputPerMillion: 0.25m, OutputPerMillion: 15m),
    ]);

    [Fact]
    public async Task A_live_model_call_records_the_served_model_its_tokens_and_a_frozen_cost()
    {
        await using var provider = new FakeOpenAiProvider(Findings);
        using var metrics = new UsageListener();
        using var spans = new SpanListener();

        var call = await RunSpecialistAsync(provider, metrics.Metrics);

        // Cached tokens are part of the input, reasoning part of the output:
        // (1,200 - 1,000) x $5 + 1,000 x $0.50 + 300 x $30, per million tokens = $0.0105.
        var payload = call.RootElement;
        payload.GetProperty("agent").GetString().Should().Be(AgentDefinitions.ThreatIntel);
        payload.GetProperty("modelAlias").GetString().Should().Be(AgentDefinitions.Models.Specialist);
        payload.GetProperty("servedModel").GetString().Should().Be(ServedModel);
        payload.GetProperty("model").GetString().Should().Be(ServedModel, "the response's model id is the served build, not the gateway alias");
        payload.GetProperty("inputTokens").GetInt64().Should().Be(1200);
        payload.GetProperty("cachedInputTokens").GetInt64().Should().Be(1000);
        payload.GetProperty("outputTokens").GetInt64().Should().Be(300);
        payload.GetProperty("reasoningTokens").GetInt64().Should().Be(100);
        payload.GetProperty("totalTokens").GetInt64().Should().Be(1500);
        var cost = payload.GetProperty("cost");
        cost.GetProperty("amount").GetDecimal().Should().Be(0.0105m);
        cost.GetProperty("currency").GetString().Should().Be("USD");
        cost.GetProperty("source").GetString().Should().Be("local");
        cost.GetProperty("priceVersion").GetString().Should().Be("test-prices-1");
        payload.GetProperty("gatewayCost").GetDecimal().Should().Be(0.0105m);
        payload.GetProperty("gatewayCallId").GetString().Should().Be("call-0001");

        // The chat span: the served build as gen_ai.response.model, the agent and the investigation scope's id.
        var chat = spans.Chat.Should().ContainSingle(span => (string?)span.GetTagItem("gen_ai.response.model") == ServedModel).Subject;
        chat.GetTagItem(ProviderResponseChatClient.AgentNameTag).Should().Be(AgentDefinitions.ThreatIntel);
        chat.GetTagItem(ProviderResponseChatClient.InvestigationIdTag).Should().NotBeNull();

        // Metrics: strictly positive token contributions with the agent; cost with currency and source; no ids.
        metrics.Sum("gen_ai.client.inference.usage.input_tokens").Should().Be(1200);
        metrics.Sum("gen_ai.client.inference.usage.output_tokens").Should().Be(300);
        metrics.Sum("gen_ai.client.inference.usage.cache_read.input_tokens").Should().Be(1000);
        metrics.Sum("gen_ai.client.inference.usage.reasoning.output_tokens").Should().Be(100);
        metrics.Sum("vigil.model.cost").Should().BeApproximately(0.0105, 1e-12);
        metrics.Tags.Should().OnlyContain(tags => (string?)tags["gen_ai.agent.name"] == AgentDefinitions.ThreatIntel
            && (string?)tags["gen_ai.response.model"] == ServedModel && !tags.ContainsKey(ProviderResponseChatClient.InvestigationIdTag));
        metrics.Tags.Where(t => t.ContainsKey("gen_ai.token.modality")).Should().OnlyContain(t => (string?)t["gen_ai.token.modality"] == "unknown");
    }

    [Fact]
    public async Task Straight_from_OpenAI_the_build_the_response_reports_is_the_served_model_and_it_is_priced()
    {
        // OpenAI sends no served-model header; the body's model is the dated build.
        await using var provider = new FakeOpenAiProvider(Findings) { Headers = new(), BodyModel = OpenAiBuild };

        var call = await RunSpecialistAsync(provider, metrics: null);

        // (1,200 - 1,000) x $2.50 + 1,000 x $0.25 + 300 x $15, per million tokens = $0.00525.
        var payload = call.RootElement;
        payload.GetProperty("servedModel").GetString().Should().Be(OpenAiBuild);
        payload.GetProperty("model").GetString().Should().Be(OpenAiBuild);
        payload.GetProperty("cost").GetProperty("amount").GetDecimal().Should().Be(0.00525m);
        payload.GetProperty("gatewayCost").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Behind_a_gateway_without_the_header_the_alias_is_recorded_and_stays_unpriced_never_free()
    {
        await using var provider = new FakeOpenAiProvider(Findings) { Headers = new() };

        var call = await RunSpecialistAsync(provider, metrics: null);

        var payload = call.RootElement;
        payload.GetProperty("servedModel").GetString().Should().Be(provider.BodyModel, "the response names only the gateway's alias");
        payload.GetProperty("model").GetString().Should().Be(provider.BodyModel);
        payload.GetProperty("inputTokens").GetInt64().Should().Be(1200);
        payload.GetProperty("cost").ValueKind.Should().Be(JsonValueKind.Null, "the alias is not in the price table");
        payload.GetProperty("gatewayCost").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void Prices_apply_to_matching_builds_and_unknown_models_or_missing_usage_stay_unpriced()
    {
        var usage = new UsageDetails { InputTokenCount = 2_000_000, CachedInputTokenCount = 1_000_000, OutputTokenCount = 100_000 };

        Pricing.Price("gpt-chat-latest-2026-10-07", usage)!.Amount.Should().Be(5m + 0.5m + 3m);
        Pricing.Price("gpt-chat-latest", usage)!.Amount.Should().Be(8.5m);
        Pricing.Price("gpt-4o-2024-08-06", usage).Should().BeNull("a model the table does not know is unpriced");
        Pricing.Price(null, usage).Should().BeNull("an unknown served model is unpriced");
        Pricing.Price(ServedModel, new UsageDetails { InputTokenCount = 10 }).Should().BeNull("incomplete usage is unpriced");
        Pricing.Price(ServedModel, null).Should().BeNull();
        ModelPricing.None.Price(ServedModel, usage).Should().BeNull();
    }

    [Fact]
    public void The_price_table_comes_from_configuration_and_a_bad_one_fails_at_startup()
    {
        ModelPricing.FromConfiguration(Configuration(new())).Should().BeSameAs(ModelPricing.None);

        var pricing = ModelPricing.FromConfiguration(Configuration(new()
        {
            ["Version"] = "v7",
            ["Currency"] = "USD",
            ["Models:0:Match"] = "^m$",
            ["Models:0:InputPerMillion"] = "1",
            ["Models:0:CachedInputPerMillion"] = "0.1",
            ["Models:0:OutputPerMillion"] = "2",
        }));
        pricing.Price("m", new UsageDetails { InputTokenCount = 1_000_000, OutputTokenCount = 1_000_000 })!.Should()
            .Be(new ModelCost(3m, "USD", "local", "v7"));

        FluentActions.Invoking(() => ModelPricing.FromConfiguration(Configuration(new() { ["Models:0:Match"] = "^m$", ["Models:0:InputPerMillion"] = "x" })))
            .Should().Throw<InvalidOperationException>().WithMessage("*InputPerMillion*");
        FluentActions.Invoking(() => new ModelPricing(string.Empty, "USD", [new ModelPrice("^m$", 1, 1, 1)]))
            .Should().Throw<InvalidOperationException>().WithMessage("*Version*");
        FluentActions.Invoking(() => new ModelPricing("v", "USD", [new ModelPrice("^m$", -1, 1, 1)]))
            .Should().Throw<InvalidOperationException>().WithMessage("*negative*");
    }

    [Fact]
    public void The_worker_ships_prices_for_the_models_it_is_run_with()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build();
        var pricing = ModelPricing.FromConfiguration(configuration);

        pricing.Price(ServedModel, new UsageDetails { InputTokenCount = 1_000_000, CachedInputTokenCount = 0, OutputTokenCount = 1_000_000 })!
            .Amount.Should().Be(35m, "Azure retail Global: $5 input and $30 output per million tokens");
        pricing.Price(OpenAiBuild, new UsageDetails { InputTokenCount = 1_000_000, CachedInputTokenCount = 0, OutputTokenCount = 1_000_000 })!
            .Amount.Should().Be(17.5m, "OpenAI Standard: $2.50 input and $15 output per million tokens");
        pricing.Price("gpt-5.4-mini-2026-03-17", new UsageDetails { InputTokenCount = 1, OutputTokenCount = 1 })
            .Should().BeNull("gpt-5.4-mini has its own price and is not covered by the gpt-5.4 entry");
    }

    /// <summary>Runs one specialist through the worker host's live pipeline and returns its single MODEL_CALL payload.</summary>
    private async Task<JsonDocument> RunSpecialistAsync(FakeOpenAiProvider provider, ModelUsageMetrics? metrics)
    {
        var configuration = Configuration(new()
        {
            ["Mode"] = ModelClientRegistry.LiveMode,
            ["Providers:fake:Endpoint"] = provider.Endpoint.ToString(),
            ["Providers:fake:ApiKey"] = "test-key",
            [$"Aliases:{AgentDefinitions.Models.Manager}"] = "fake:gpt5_series/gpt-5-chat",
            [$"Aliases:{AgentDefinitions.Models.Specialist}"] = "fake:gpt5_series/gpt-5-chat",
            [$"Aliases:{AgentDefinitions.Models.SubAgent}"] = "fake:gpt5_series/gpt-5-chat",
        }, prefix: "Vigil:Models");
        var harness = new VigilWorkerHarness(server, new ScriptedModels())
        {
            Plugin = stores =>
            {
                var registry = ModelClientRegistry.FromConfiguration(configuration,
                    (alias, client) => new RecordingChatClient(client, stores, TimeProvider.System, alias, Pricing, metrics));
                return new MicrosoftAgentFrameworkPlugin(new MicrosoftAgentFrameworkPluginOptions
                {
                    ChatClients = registry.Factories.ToDictionary(pair => pair.Key, pair => pair.Value),
                });
            },
        };

        JsonDocument? payload = null;
        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, "Check 203.0.113.50.");
            await handle.GetResultAsync();
            var call = (await harness.Stores.ReadAsync(handle.Id, cancellationToken: TestContext.Current.CancellationToken))
                .Select(e => e.Event).Should().ContainSingle(e => e.Type == EventTypes.ModelCall).Subject;
            call.EventId.Should().StartWith($"{handle.Id}@{handle.ResultRunId}/", "event ids carry the run id");
            payload = JsonDocument.Parse(call.Payload);
        });

        return payload!;
    }

    private static string Findings() => JsonSerializer.Serialize(new SpecialistFindings(
        AgentDefinitions.ThreatIntel,
        "203.0.113.50 is a known command-and-control address.",
        [new Observation("Listed in two threat feeds.", ["intel:203.0.113.50"])],
        [new Inference("The host talked to C2.", 0.8, ["intel:203.0.113.50"])],
        ["Isolate the host."],
        []), Web);

    private static IConfiguration Configuration(Dictionary<string, string?> values, string prefix = ModelPricing.Section) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => $"{prefix}:{v.Key}", v => v.Value)).Build();

    /// <summary>The token and cost counters of one <see cref="ModelUsageMetrics"/> instance.</summary>
    private sealed class UsageListener : IDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Name, double Value, Dictionary<string, object?> Tags)> _measurements = new();

        public UsageListener()
        {
            var factory = _services.GetRequiredService<IMeterFactory>();
            Metrics = new ModelUsageMetrics(factory);
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == ModelUsageMetrics.MeterName && ReferenceEquals(instrument.Meter.Scope, factory))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
            _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i, v, tags));
            _listener.Start();
        }

        public ModelUsageMetrics Metrics { get; }

        public IEnumerable<Dictionary<string, object?>> Tags => _measurements.Select(m => m.Tags);

        public double Sum(string name) => _measurements.Where(m => m.Name == name).Sum(m => m.Value);

        public void Dispose()
        {
            _listener.Dispose();
            _services.Dispose();
        }

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags)
            {
                copy[tag.Key] = tag.Value;
            }

            _measurements.Enqueue((instrument.Name, value, copy));
        }
    }

    /// <summary>The chat spans of the model clients (MEAI's <c>UseOpenTelemetry</c> on the worker's source).</summary>
    private sealed class SpanListener : IDisposable
    {
        private readonly ActivityListener _listener;

        public SpanListener()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == ModelClientRegistry.TelemetrySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = Chat.Enqueue,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public ConcurrentQueue<Activity> Chat { get; } = new();

        public void Dispose() => _listener.Dispose();
    }
}
