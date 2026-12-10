using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Temporalio.Activities;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;
using Vigil.Orchestration.Events;
using Vigil.Orchestration.Interceptors;

namespace Vigil.Worker.Models;

/// <summary>
/// Records every model call attempt (inside the plugin's <c>InvokeModel</c> activity) as a <c>MODEL_CALL</c> event, the
/// investigation's usage record: agent, model alias, the model the response reports and the served build (the response's
/// model id, refined by a provider header that names the build), token counts (input including cached, output including
/// reasoning), the cost frozen from the price table, the gateway's own cost as a check, latency, attempt and finish
/// reason. The event id derives from workflow id, run id, activity id and attempt (idempotent; unique across
/// continue-as-new). Prompts and completions are not copied into the event (they are
/// in the workflow history and the context packets). A failed write fails the activity, so the event log is never
/// silently incomplete. Token and cost metrics are recorded for every call (<see cref="ModelUsageMetrics"/>).
/// </summary>
public sealed class RecordingChatClient(
    IChatClient inner, IEventLog events, TimeProvider time, string modelAlias, ModelPricing? pricing = null, ModelUsageMetrics? metrics = null)
    : DelegatingChatClient(inner)
{
    private readonly ModelPricing _pricing = pricing ?? ModelPricing.None;

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var provider = ProviderResponseScope.Enter();
        var stopwatch = Stopwatch.StartNew();
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        stopwatch.Stop();

        // The framework's ModelId is the model the response reports (OpenAI: the dated build); a provider header that
        // names the build (Azure, forwarded by LiteLLM) refines it and is already copied into ModelId by
        // ProviderResponseChatClient. Behind a gateway without that header this is the gateway's alias.
        var served = provider.Response?.ServedModel ?? response.ModelId;
        var usage = response.Usage;
        var cost = _pricing.Price(served, usage);
        var agent = AgentInstructions.AgentName(options?.Instructions) ?? "unknown";
        var metadata = this.GetService<ChatClientMetadata>();
        metrics?.Record(new ModelCallTags(agent, metadata?.ProviderName ?? "unknown", options?.ModelId ?? metadata?.DefaultModelId, response.ModelId), usage, cost);

        if (ActivityExecutionContext.HasCurrent && InvestigationContext.Current is { } scope)
        {
            var info = ActivityExecutionContext.Current.Info;
            await events.AppendAsync([new InvestigationEvent(
                $"{ActivityEventIds.For(info)}#model-{info.Attempt}",
                scope.InvestigationId,
                EventTypes.ModelCall,
                agent,
                time.GetUtcNow(),
                JsonSerializer.Serialize(new
                {
                    agent,
                    modelAlias,
                    model = response.ModelId,
                    servedModel = served,
                    inputTokens = usage?.InputTokenCount,
                    cachedInputTokens = usage?.CachedInputTokenCount,
                    outputTokens = usage?.OutputTokenCount,
                    reasoningTokens = usage?.ReasoningTokenCount,
                    totalTokens = usage?.TotalTokenCount,
                    cost = cost is null ? null : new { amount = cost.Amount, currency = cost.Currency, source = cost.Source, priceVersion = cost.PriceVersion },
                    gatewayCost = provider.Response?.GatewayCost,
                    gatewayCallId = provider.Response?.GatewayCallId,
                    latencyMs = stopwatch.ElapsedMilliseconds,
                    attempt = info.Attempt,
                    finishReason = response.FinishReason?.Value,
                }, WorkflowEvents.Json),
                info.WorkflowId,
                Activity.Current?.TraceId.ToString())], cancellationToken);
        }

        return response;
    }
}
