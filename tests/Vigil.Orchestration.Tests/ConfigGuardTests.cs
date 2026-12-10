using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Temporalio.Exceptions;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Temporalio.Extensions.MicrosoftAgentFramework.Testing;
using Vigil.Agents;
using Vigil.Orchestration.Tests.Support;
using Vigil.Worker.Models;

namespace Vigil.Orchestration.Tests;

/// <summary>A chat-client pipeline with function invocation never reaches a running worker.</summary>
public sealed class ConfigGuardTests(TemporalServerFixture server)
{
    [Fact]
    public void Worker_startup_validation_rejects_a_FunctionInvokingChatClient()
    {
        var registry = new ModelClientRegistry(new Dictionary<string, Func<IChatClient>>
        {
            [AgentDefinitions.Models.Specialist] = () => new FakeChatClient(ScriptedResponse.Text("x")).AsBuilder().UseFunctionInvocation().Build(),
        });

        registry.Invoking(r => r.Validate())
            .Should().Throw<InvalidOperationException>().WithMessage("*FunctionInvokingChatClient*");
    }

    [Fact]
    public void Default_scripted_configuration_validates_and_covers_every_model_alias()
    {
        var registry = ModelClientRegistry.FromConfiguration(new ConfigurationBuilder().Build());

        registry.Validate();
        registry.Factories.Keys.Should().BeEquivalentTo(ModelClientRegistry.RequiredAliases);
        AgentCatalog.CreateDefault().Definitions.Select(d => d.ModelAlias).Should().OnlyContain(alias => registry.Factories.ContainsKey(alias));
    }

    [Fact]
    public void Live_configuration_without_aliases_fails_fast()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Vigil:Models:Mode"] = "Live" })
            .Build();

        FluentActions.Invoking(() => ModelClientRegistry.FromConfiguration(configuration))
            .Should().Throw<InvalidOperationException>().WithMessage("*Aliases:manager*");
    }

    [Fact]
    public async Task The_plugin_itself_fails_the_model_call_with_MicrosoftAgentFrameworkConfigurationError()
    {
        var forbidden = new FakeChatClient(ScriptedResponse.Text("x")).AsBuilder().UseFunctionInvocation().Build();
        var plugin = new MicrosoftAgentFrameworkPlugin(new MicrosoftAgentFrameworkPluginOptions
        {
            ChatClients = new Dictionary<string, Func<IChatClient>> { [AgentDefinitions.Models.Specialist] = () => forbidden },
        });
        var harness = new VigilWorkerHarness(server, new ScriptedModels());
        using var worker = new VigilWorkers(server.Environment.Client, VigilWorkerOptions.Create(harness.TaskQueue, harness.Services, plugin));

        await worker.ExecuteAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, "Anything.");
            var failure = await FluentActions.Awaiting(() => handle.GetResultAsync()).Should().ThrowAsync<WorkflowFailedException>();

            ErrorTypes(failure.Which).Should().Contain("MicrosoftAgentFrameworkConfigurationError");
        }, TestContext.Current.CancellationToken);
    }

    private static IEnumerable<string> ErrorTypes(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is ApplicationFailureException { ErrorType: { } type })
            {
                yield return type;
            }
        }
    }
}
