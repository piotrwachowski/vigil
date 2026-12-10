using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vigil.Api.Tests;

/// <summary>
/// The API contract: its OpenAPI document is a reviewed artifact, <c>docs/api/openapi.json</c>. Any change
/// to it fails this test until re-recorded with <c>VIGIL_UPDATE_SNAPSHOTS=1</c> and reviewed (a breaking change shows up
/// in the diff). The UI generates its TypeScript client from the same file (<c>npm run api:generate</c>); the UI build
/// compiles it, and <c>npm run api:check</c> fails when the generated client is stale.
/// </summary>
public sealed class OpenApiContractTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    public const string UpdateVariable = "VIGIL_UPDATE_SNAPSHOTS";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string ContractPath([CallerFilePath] string caller = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(caller)!, "..", "..", "docs", "api", "openapi.json"));

    [Fact]
    public async Task The_OpenAPI_document_matches_the_reviewed_contract()
    {
        using var client = factory.CreateClient();
        var document = JsonNode.Parse(await client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken))!;
        var actual = document.ToJsonString(Indented).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ContractPath())!);
            await File.WriteAllTextAsync(ContractPath(), actual, TestContext.Current.CancellationToken);
            return;
        }

        File.Exists(ContractPath()).Should().BeTrue($"record the contract with {UpdateVariable}=1 and review it");
        var expected = (await File.ReadAllTextAsync(ContractPath(), TestContext.Current.CancellationToken)).Replace("\r\n", "\n", StringComparison.Ordinal);
        actual.Should().Be(expected, $"the API contract changed; if intended, re-record with {UpdateVariable}=1, review the diff and regenerate the UI client");
    }

    [Fact]
    public async Task The_event_stream_is_described_with_an_OpenAPI_3_2_item_schema()
    {
        using var client = factory.CreateClient();
        var document = JsonElement.Parse(await client.GetStringAsync(new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken));

        document.GetProperty("openapi").GetString().Should().StartWith("3.2");
        var stream = document.GetProperty("paths").GetProperty("/api/investigations/{id}/events").GetProperty("get")
            .GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("text/event-stream");
        stream.GetProperty("itemSchema").GetProperty("properties").GetProperty("data").GetProperty("$ref").GetString()
            .Should().EndWith("/EventEnvelope");
    }
}
