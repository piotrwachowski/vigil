using System.ClientModel;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using OpenAI;

namespace Vigil.Evals;

/// <summary>
/// A plain chat client for a model of a configured provider (<c>Vigil:Models:Providers:&lt;provider&gt;</c>: an
/// OpenAI-compatible endpoint and its key). Used outside Temporal, so the provider client's own retries are left on.
/// </summary>
internal static class ProviderClient
{
    public static IChatClient Create(IConfiguration configuration, string provider, string model)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection($"Vigil:Models:Providers:{provider}");
        var key = section["ApiKey"] is { Length: > 0 } direct
            ? direct
            : Environment.GetEnvironmentVariable(section["ApiKeyEnvironmentVariable"] ?? string.Empty)
                ?? throw new InvalidOperationException($"{section.Path}: no API key (ApiKey or ApiKeyEnvironmentVariable).");
        var options = new OpenAIClientOptions();
        if (section["Endpoint"] is { Length: > 0 } endpoint)
        {
            options.Endpoint = new Uri(endpoint);
        }

        return new OpenAIClient(new ApiKeyCredential(key), options).GetChatClient(model).AsIChatClient();
    }
}
