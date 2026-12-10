using System.Reflection;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Temporalio.Client;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Temporalio.Extensions.MicrosoftAgentFramework.Testing;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// Package compatibility: MAF 1.28.x, Microsoft.Extensions.AI 11.0.x and the Temporal MAF plugin 0.0.1
/// (built against MEAI 10.11) load and work together on net11.0. If a package upgrade breaks binary
/// compatibility, these tests fail before any workflow test does.
/// </summary>
public sealed class PackageCompatibilityTests
{
    [Fact]
    public void Resolved_package_versions_match_the_pins()
    {
        MajorMinor(typeof(IChatClient).Assembly).Should().Be("11.0", "Microsoft.Extensions.AI.Abstractions is pinned to 11.0.x");
        MajorMinor(typeof(ChatClientBuilder).Assembly).Should().Be("11.0", "Microsoft.Extensions.AI is pinned to 11.0.x");
        MajorMinor(typeof(AIAgent).Assembly).Should().Be("1.28", "Microsoft.Agents.AI is pinned to 1.28.x");
        MajorMinor(typeof(TemporalClient).Assembly).Should().Be("1.22", "Temporalio is pinned to 1.22.x");
        MajorMinor(typeof(TemporalAgent).Assembly).Should().Be("0.0", "the Temporal MAF plugin is pinned to 0.0.1");
    }

    [Fact]
    public async Task Plugin_fake_chat_client_works_against_MEAI_11()
    {
        // FakeChatClient is compiled against MEAI 10.11; calling it through the MEAI 11 interface proves binary compatibility.
        using IChatClient client = new FakeChatClient(ScriptedResponse.Text("pong"));

        var response = await client.GetResponseAsync("ping", cancellationToken: TestContext.Current.CancellationToken);

        response.Text.Should().Be("pong");
    }

    [Fact]
    public async Task Plugin_scripted_tool_call_produces_MEAI_function_call_content()
    {
        using IChatClient client = new FakeChatClient(
            ScriptedResponse.ToolCalls(("lookup_ioc", new Dictionary<string, object?> { ["indicator"] = "203.0.113.7" }!)));

        var response = await client.GetResponseAsync("investigate", cancellationToken: TestContext.Current.CancellationToken);

        var call = response.Messages.SelectMany(message => message.Contents).OfType<FunctionCallContent>().Should().ContainSingle().Subject;
        call.Name.Should().Be("lookup_ioc");
        call.Arguments.Should().ContainKey("indicator");
    }

    [Fact]
    public void Plugin_agent_options_accept_MEAI_11_chat_options()
    {
        var options = new TemporalAgentOptions
        {
            Name = "compat-check",
            ChatOptions = new ChatOptions { Instructions = "Reply with pong." },
            AllowConcurrentInvocation = true,
            MaximumIterationsPerRun = 3,
        };

        options.ChatOptions.Instructions.Should().Be("Reply with pong.");
        options.MaximumIterationsPerRun.Should().Be(3);
    }

    /// <summary>Major.minor of the package version (AssemblyInformationalVersion; AssemblyVersion is often frozen).</summary>
    private static string MajorMinor(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? throw new InvalidOperationException($"{assembly.GetName().Name} has no informational version");
        var version = Version.Parse(informational.Split('+', '-')[0]);
        return $"{version.Major}.{version.Minor}";
    }
}
