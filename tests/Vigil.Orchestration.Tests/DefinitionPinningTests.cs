using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Temporalio.Common;
using Temporalio.Extensions.MicrosoftAgentFramework;
using Temporalio.Worker;
using Vigil.Agents;
using Vigil.Contracts.Agents;
using Vigil.Orchestration.Tests.Support;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// The agent definition a workflow resolved is pinned in its history. Changing the prompt mid-run does
/// not affect the running agent (even though the worker replays every step from history), new runs get the new prompt,
/// and the history still replays.
/// </summary>
public sealed class DefinitionPinningTests(TemporalServerFixture server)
{
    [Fact]
    public async Task Changing_a_prompt_mid_run_does_not_affect_the_running_agent_and_replay_still_passes()
    {
        var prompts = new ConcurrentDictionary<string, string>(
            AgentDefinitions.All.ToDictionary(d => d.Name, d => PromptFiles.Load(d.Name)));
        var original = prompts[AgentDefinitions.ThreatIntel];
        var changed = original + "\n\nNew rule added while an investigation is running.";

        using var firstCallSeen = new ManualResetEventSlim();
        using var promptChanged = new ManualResetEventSlim();
        var models = new ScriptedModels().On(AgentDefinitions.ThreatIntel, call =>
        {
            if (call.Turn == 0)
            {
                firstCallSeen.Set();
                promptChanged.Wait(TimeSpan.FromSeconds(30));
                return Reply.ToolCall(ToolNames.LookupIndicator, new { indicator = "203.0.113.7" })(call);
            }

            return Reply.Findings("done")(call);
        });
        var harness = new VigilWorkerHarness(server, models)
        {
            Catalog = new AgentCatalog(AgentDefinitions.All, name => prompts[name]),
            MaxCachedWorkflows = 0,
        };

        await harness.RunAsync(async () =>
        {
            var running = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, "Check 203.0.113.7.");
            await Task.Run(() => firstCallSeen.Wait(TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken);
            prompts[AgentDefinitions.ThreatIntel] = changed;
            promptChanged.Set();
            await running.GetResultAsync();

            var runningCalls = models.Calls.ToList();
            runningCalls.Should().HaveCount(2);
            runningCalls.Should().AllSatisfy(call => call.Options!.Instructions.Should().Be(original));

            // The pinned spec (with the original prompt's version) is the resolve activity's result in history.
            var originalVersion = AgentDefinitions.All.Single(d => d.Name == AgentDefinitions.ThreatIntel)
                .ToSpec(original, AgentPlacement.ChildWorkflow).InstructionsVersion;
            var history = await running.FetchHistoryAsync();
            var resolved = history.Events.First(e => e.ActivityTaskCompletedEventAttributes is not null)
                .ActivityTaskCompletedEventAttributes.Result.Payloads_.Single().Data.ToStringUtf8();
            resolved.Should().Contain(originalVersion);

            // A run started after the change gets the new prompt.
            var later = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, "Check 203.0.113.7 again.");
            await later.GetResultAsync();
            models.Calls.Skip(2).Should().AllSatisfy(call => call.Options!.Instructions.Should().Be(changed));

            // The running agent's history still replays against the current code (and the changed catalog is not consulted).
            var replayer = new WorkflowReplayer(new WorkflowReplayerOptions
            {
                Plugins = [new MicrosoftAgentFrameworkPlugin(new MicrosoftAgentFrameworkPluginOptions
                {
                    ChatClients = new Dictionary<string, Func<IChatClient>>(),
                })],
                Interceptors = WorkerComponents.WorkflowInterceptors(),
            }.AddWorkflow<Workflows.SpecialistWorkflow>());
            var replay = await replayer.ReplayWorkflowAsync(
                new WorkflowHistory(running.Id, history.Events), throwOnReplayFailure: false, TestContext.Current.CancellationToken);
            replay.ReplayFailure.Should().BeNull();
        });
    }
}
