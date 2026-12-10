using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.AI;

namespace Vigil.Worker.Models;

/// <summary>
/// Token and cost counters per model call, recorded in the model activity where every paid attempt is seen.
/// <list type="bullet">
/// <item>Tokens: the OpenTelemetry GenAI usage counters. Each measurement is strictly positive; the token modality is
/// <c>unknown</c>. Cached and reasoning tokens are subsets of input and output.</item>
/// <item>Every measurement carries the agent (<c>gen_ai.agent.name</c>, low cardinality).</item>
/// <item>Cost: <c>vigil.model.cost</c>, with <c>gen_ai.usage.cost.currency</c> and <c>gen_ai.usage.cost.source</c>.</item>
/// </list>
/// No investigation id: ids are unbounded and belong on spans and in the event log, not on metric dimensions.
/// </summary>
public sealed class ModelUsageMetrics
{
    public const string MeterName = "Vigil.Models.Usage";
    private const string UnknownModality = "unknown";

    private readonly Counter<long> _input;
    private readonly Counter<long> _output;
    private readonly Counter<long> _cacheRead;
    private readonly Counter<long> _reasoning;
    private readonly Counter<double> _cost;

    public ModelUsageMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _input = meter.CreateCounter<long>("gen_ai.client.inference.usage.input_tokens", "{token}", "The number of input (prompt) tokens used, including cached tokens.");
        _output = meter.CreateCounter<long>("gen_ai.client.inference.usage.output_tokens", "{token}", "The number of output (completion) tokens used, including reasoning tokens.");
        _cacheRead = meter.CreateCounter<long>("gen_ai.client.inference.usage.cache_read.input_tokens", "{token}", "The number of input tokens served from a provider-managed cache.");
        _reasoning = meter.CreateCounter<long>("gen_ai.client.inference.usage.reasoning.output_tokens", "{token}", "The number of output tokens used for reasoning.");
        _cost = meter.CreateCounter<double>("vigil.model.cost", "{cost}", "The cost of model calls, computed by Vigil from its price table.");
    }

    public void Record(ModelCallTags call, UsageDetails? usage, ModelCost? cost)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (usage is not null)
        {
            AddPositive(_input, usage.InputTokenCount, call.Tags(UnknownModality));
            AddPositive(_output, usage.OutputTokenCount, call.Tags(UnknownModality));
            AddPositive(_cacheRead, usage.CachedInputTokenCount, call.Tags(UnknownModality));
            AddPositive(_reasoning, usage.ReasoningTokenCount, call.Tags());
        }

        if (cost is { Amount: > 0 })
        {
            var tags = call.Tags();
            tags.Add("gen_ai.usage.cost.currency", cost.Currency);
            tags.Add("gen_ai.usage.cost.source", cost.Source);
            _cost.Add((double)cost.Amount, tags);
        }
    }

    private static void AddPositive(Counter<long> counter, long? value, in TagList tags)
    {
        if (value is > 0 and var count)
        {
            counter.Add(count, tags);
        }
    }
}

/// <summary>The attributes of one model call's measurements (all low cardinality).</summary>
public sealed record ModelCallTags(string Agent, string Provider, string? RequestModel, string? ResponseModel)
{
    public TagList Tags(string? modality = null)
    {
        var tags = new TagList
        {
            { "gen_ai.operation.name", "chat" },
            { "gen_ai.provider.name", Provider },
            { "gen_ai.agent.name", Agent },
        };
        if (modality is not null)
        {
            tags.Add("gen_ai.token.modality", modality);
        }

        if (RequestModel is not null)
        {
            tags.Add("gen_ai.request.model", RequestModel);
        }

        if (ResponseModel is not null)
        {
            tags.Add("gen_ai.response.model", ResponseModel);
        }

        return tags;
    }
}
