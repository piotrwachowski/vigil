using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;
using Vigil.Agents;
using Vigil.Simulation.Models;

namespace Vigil.Worker.Models;

/// <summary>
/// Chat-client factories per logical model alias (worker only; workflows carry only the alias).
/// <list type="bullet">
/// <item><c>Vigil:Models:Mode = Scripted</c> (default): deterministic scripts for the built-in scenarios, no credentials.</item>
/// <item><c>Vigil:Models:Mode = Live</c>: <c>Vigil:Models:Aliases:&lt;alias&gt; = "&lt;provider&gt;:&lt;model&gt;"</c> and
/// <c>Vigil:Models:Providers:&lt;provider&gt;:{Endpoint,ApiKey|ApiKeyEnvironmentVariable}</c>. Providers speak the OpenAI API (OpenAI, the Azure
/// OpenAI v1 endpoint, Ollama's <c>/v1</c>, a LiteLLM proxy).</item>
/// </list>
/// Each client is <c>UseOpenTelemetry</c> around <see cref="ProviderResponseChatClient"/> around the provider client, whose
/// HTTP pipeline reads the served model and the gateway's cost (<see cref="ProviderResponsePolicy"/>).
/// Provider retries are off (Temporal retries the model activity); there is no <c>FunctionInvokingChatClient</c>
/// (the plugin runs tools in the workflow). <see cref="Validate"/> builds every client at startup and refuses one
/// that contains function invocation, so a bad pipeline fails the worker before it polls.
/// </summary>
public sealed class ModelClientRegistry
{
    public const string ScriptedMode = "Scripted";
    public const string LiveMode = "Live";
    public const string TelemetrySourceName = "Vigil.Models";

    public static IReadOnlyList<string> RequiredAliases { get; } =
        [AgentDefinitions.Models.Manager, AgentDefinitions.Models.Specialist, AgentDefinitions.Models.SubAgent];

    public ModelClientRegistry(IReadOnlyDictionary<string, Func<IChatClient>> factories)
    {
        ArgumentNullException.ThrowIfNull(factories);
        Factories = factories;
    }

    public IReadOnlyDictionary<string, Func<IChatClient>> Factories { get; }

    /// <param name="decorate">Wraps each alias's client (event recording, test spies); receives the alias.</param>
    public static ModelClientRegistry FromConfiguration(IConfiguration configuration, Func<string, IChatClient, IChatClient>? decorate = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        decorate ??= (_, client) => client;

        var section = configuration.GetSection("Vigil:Models");
        var mode = section["Mode"] ?? ScriptedMode;

        if (string.Equals(mode, ScriptedMode, StringComparison.OrdinalIgnoreCase))
        {
            var delay = TimeSpan.FromMilliseconds(section.GetValue("Scripted:DelayMs", 0));
            var scripted = Instrument(ScenarioScripts.CreateClient(delay));
            return new(RequiredAliases.ToDictionary(
                alias => alias,
                alias => { var client = decorate(alias, scripted); return (Func<IChatClient>)(() => client); },
                StringComparer.Ordinal));
        }

        if (!string.Equals(mode, LiveMode, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Vigil:Models:Mode must be '{ScriptedMode}' or '{LiveMode}', not '{mode}'.");
        }

        var factories = new Dictionary<string, Func<IChatClient>>(StringComparer.Ordinal);
        foreach (var alias in RequiredAliases)
        {
            var binding = section[$"Aliases:{alias}"]
                ?? throw new InvalidOperationException($"Vigil:Models:Aliases:{alias} is not configured (\"<provider>:<model>\").");
            var separator = binding.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0 || separator == binding.Length - 1)
            {
                throw new InvalidOperationException($"Vigil:Models:Aliases:{alias} must be \"<provider>:<model>\", not '{binding}'.");
            }

            var provider = section.GetSection($"Providers:{binding[..separator]}");
            var model = binding[(separator + 1)..];
            factories[alias] = () => decorate(alias, Instrument(CreateOpenAiCompatible(provider, model)));
        }

        return new(factories);
    }

    /// <summary>Builds every client once and rejects pipelines the plugin cannot use.</summary>
    public void Validate()
    {
        foreach (var (alias, factory) in Factories)
        {
            var client = factory() ?? throw new InvalidOperationException($"The chat client factory for '{alias}' returned null.");
            if (client.GetService<FunctionInvokingChatClient>() is not null)
            {
                throw new InvalidOperationException(
                    $"The chat client for model alias '{alias}' contains a FunctionInvokingChatClient. Tools must run in the " +
                    "workflow (Temporal MAF plugin), not inside the model activity; remove UseFunctionInvocation().");
            }
        }
    }

    // The first factory added is the outermost: the OpenTelemetry span wraps ProviderResponseChatClient, so the span gets
    // the served model (gen_ai.response.model) and the agent and investigation tags.
    private static IChatClient Instrument(IChatClient client) =>
        client.AsBuilder().UseOpenTelemetry(sourceName: TelemetrySourceName).Use(inner => new ProviderResponseChatClient(inner)).Build();

    private static IChatClient CreateOpenAiCompatible(IConfigurationSection provider, string model) =>
        CreateOpenAiClient(provider).GetChatClient(model).AsIChatClient();

    /// <summary>An OpenAI-API client for a configured provider, with provider retries off (Temporal retries activities).</summary>
    internal static OpenAIClient CreateOpenAiClient(IConfigurationSection provider)
    {
        // The key itself (user-secrets, environment) or the name of an environment variable that holds it, so
        // committed configuration never contains a secret.
        var apiKey = provider["ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey) && provider["ApiKeyEnvironmentVariable"] is { Length: > 0 } variable)
        {
            apiKey = Environment.GetEnvironmentVariable(variable);
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                $"{provider.Path}: set ApiKey (user-secrets or environment) or ApiKeyEnvironmentVariable naming a variable that is set.");
        }

        var options = new OpenAIClientOptions
        {
            // Temporal retries the model activity; the provider client must not retry on its own.
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
        };
        options.AddPolicy(new ProviderResponsePolicy(), PipelinePosition.PerCall);
        if (provider["Endpoint"] is { Length: > 0 } endpoint)
        {
            options.Endpoint = new Uri(endpoint);
        }

        return new OpenAIClient(new ApiKeyCredential(apiKey), options);
    }
}
