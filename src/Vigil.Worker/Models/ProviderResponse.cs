using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Interceptors;

namespace Vigil.Worker.Models;

/// <summary>
/// What a model call's HTTP response says beyond its body: the model build that served it and the gateway's
/// cost. By default the served model is the body's <c>model</c> (<see cref="ChatResponse.ModelId"/>), which OpenAI sets
/// to the dated build; Azure OpenAI's body holds the deployment name (through LiteLLM, the alias) and names the build in
/// <c>x-ms-served-model</c> instead, so that header refines it when present. LiteLLM forwards provider headers with an
/// <c>llm_provider-</c> prefix and reports its own cost and call id. Header values are untrusted: a value that is too
/// long or has unexpected characters is dropped.
/// </summary>
/// <param name="ServedModel">The model build named by a response header, or null when the provider sent none.</param>
/// <param name="GatewayCost">The cost the gateway reports for the call (USD), or null.</param>
/// <param name="GatewayCallId">The gateway's id for the call, or null.</param>
public sealed record ProviderResponseInfo(string? ServedModel, decimal? GatewayCost, string? GatewayCallId);

/// <summary>
/// Carries <see cref="ProviderResponseInfo"/> from <see cref="ProviderResponsePolicy"/>, inside the OpenAI client's HTTP
/// pipeline, up to the chat clients of the same call. An <see cref="AsyncLocal{T}"/> holding a box, because a value set
/// in a callee's async flow never reaches the caller.
/// The outermost client of a call enters the scope; inner clients join it.
/// </summary>
public static class ProviderResponseScope
{
    private static readonly AsyncLocal<StrongBox<ProviderResponseInfo?>?> Box = new();

    /// <summary>Starts a scope for one model call, or joins the caller's.</summary>
    public static Scope Enter()
    {
        if (Box.Value is { } existing)
        {
            return new Scope(existing, owner: false);
        }

        var box = new StrongBox<ProviderResponseInfo?>();
        Box.Value = box;
        return new Scope(box, owner: true);
    }

    internal static void Report(ProviderResponseInfo info)
    {
        if (Box.Value is { } box)
        {
            box.Value = info;
        }
    }

    public readonly struct Scope(StrongBox<ProviderResponseInfo?> box, bool owner) : IDisposable
    {
        /// <summary>What the provider's response reported, once the call returned; null before or without headers.</summary>
        public ProviderResponseInfo? Response => box.Value;

        public void Dispose()
        {
            if (owner)
            {
                Box.Value = null;
            }
        }
    }
}

/// <summary>
/// Reads the served model and the gateway's cost and call id from every response of the OpenAI client's pipeline
/// (registered per call, before the client is built) and reports them to the current <see cref="ProviderResponseScope"/>.
/// Holds no per-request state: one instance serves all concurrent calls.
/// </summary>
public sealed class ProviderResponsePolicy : PipelinePolicy
{
    public const string ServedModelHeader = "x-ms-served-model";
    public const string ForwardedServedModelHeader = "llm_provider-x-ms-served-model";
    public const string GatewayCostHeader = "x-litellm-response-cost";
    public const string GatewayCallIdHeader = "x-litellm-call-id";

    private const int MaxLength = 200;

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        ProcessNext(message, pipeline, currentIndex);
        Capture(message);
    }

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        Capture(message);
    }

    private static void Capture(PipelineMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Response?.Headers is not { } headers)
        {
            return;
        }

        var served = Header(headers, ServedModelHeader) ?? Header(headers, ForwardedServedModelHeader);
        var cost = Header(headers, GatewayCostHeader) is { } text
            && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= 0
                ? value
                : (decimal?)null;
        ProviderResponseScope.Report(new ProviderResponseInfo(served, cost, Header(headers, GatewayCallIdHeader)));
    }

    private static string? Header(PipelineResponseHeaders headers, string name) =>
        headers.TryGetValue(name, out var raw) && raw?.Trim() is { Length: > 0 and <= MaxLength } value && value.All(Allowed)
            ? value
            : null;

    private static bool Allowed(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/' or '+';
}

/// <summary>
/// The innermost chat client of a model call (inside <c>UseOpenTelemetry</c>):
/// <list type="bullet">
/// <item>tags the chat span with the agent (<c>gen_ai.agent.name</c>) and the investigation (<c>vigil.investigation.id</c>);
/// span attributes only, never metric dimensions;</item>
/// <item>sets <see cref="ChatResponse.ModelId"/> to the served model when the provider names it, so
/// <c>gen_ai.response.model</c> is the build, not an alias.</item>
/// </list>
/// </summary>
public sealed class ProviderResponseChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public const string InvestigationIdTag = "vigil.investigation.id";
    public const string AgentNameTag = "gen_ai.agent.name";

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var scope = ProviderResponseScope.Enter();
        Tag(options);
        var response = await base.GetResponseAsync(messages, options, cancellationToken);
        if (scope.Response?.ServedModel is { } served)
        {
            response.ModelId = served;
        }

        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var scope = ProviderResponseScope.Enter();
        Tag(options);
        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            if (scope.Response?.ServedModel is { } served)
            {
                update.ModelId = served;
            }

            yield return update;
        }
    }

    private static void Tag(ChatOptions? options)
    {
        if (Activity.Current is not { IsAllDataRequested: true } span || span.Source.Name != ModelClientRegistry.TelemetrySourceName)
        {
            return;
        }

        if (AgentInstructions.AgentName(options?.Instructions) is { } agent)
        {
            span.SetTag(AgentNameTag, agent);
        }

        if (InvestigationContext.Current is { } investigation)
        {
            span.SetTag(InvestigationIdTag, investigation.InvestigationId);
        }
    }
}
