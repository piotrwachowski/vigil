using System.Net;
using Temporalio.Exceptions;
using Vigil.Agents;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Tools;

namespace Vigil.Orchestration.Tests;

/// <summary>Iteration cap, per-tool activity policies and provider error classification.</summary>
public sealed class WorkflowLimitTests(TemporalServerFixture server)
{
    [Fact]
    public async Task Maximum_iterations_per_run_caps_the_model_calls_of_an_agent()
    {
        var maxCalls = AgentCatalog.CreateDefault().Spec(AgentDefinitions.ThreatIntel).MaxModelCalls;
        var models = new ScriptedModels().On(AgentDefinitions.ThreatIntel, call => call.ToolNames.Count == 0
            ? Reply.Findings("Stopped at the iteration cap")(call)
            : Reply.ToolCall(ToolNames.LookupIndicator, new { indicator = "203.0.113.7" })(call));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, "Loop forever.");
            (await handle.GetResultAsync()).Findings.Summary.Should().Be("Stopped at the iteration cap");

            var calls = models.Calls.Where(c => c.Agent == AgentDefinitions.ThreatIntel).ToList();
            calls.Count(c => c.ToolNames.Count > 0).Should().Be(maxCalls, "the cap counts the model calls that may use tools");
            calls[^1].ToolNames.Should().BeEmpty("at the cap the agent gets one final call without tools");
        });
    }

    [Fact]
    public async Task Tool_activities_carry_their_own_timeout_and_retry_policy()
    {
        var models = new ScriptedModels().On(AgentDefinitions.ThreatIntel,
            Reply.ToolCall(ToolNames.LookupIndicator, new { indicator = "203.0.113.7" }),
            Reply.Findings("ok"));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, "Check one indicator.");
            await handle.GetResultAsync();

            var scheduled = (await harness.HistoryAsync(handle.Id))
                .Select(e => e.ActivityTaskScheduledEventAttributes)
                .Single(a => a is not null && a.ActivityType.Name == "Vigil.Tools.LookupIndicator");
            scheduled.StartToCloseTimeout.ToTimeSpan().Should().Be(ToolCatalog.QueryOptions.StartToCloseTimeout!.Value);
            scheduled.RetryPolicy.MaximumAttempts.Should().Be(ToolCatalog.QueryOptions.RetryPolicy!.MaximumAttempts);
        });
    }

    [Fact]
    public async Task A_non_retryable_4xx_provider_error_fails_the_run_without_retrying()
    {
        var models = new ScriptedModels().On(AgentDefinitions.ThreatIntel, Reply.Fail(HttpStatusCode.BadRequest));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, "Anything.");

            await FluentActions.Awaiting(() => handle.GetResultAsync()).Should().ThrowAsync<WorkflowFailedException>();
            models.CallsTo(AgentDefinitions.ThreatIntel).Should().Be(1, "a 400 is not retried");
        });
    }

    [Fact]
    public async Task A_429_provider_error_is_retried_and_the_run_completes()
    {
        var attempts = 0;
        var models = new ScriptedModels().On(AgentDefinitions.ThreatIntel, call =>
            Interlocked.Increment(ref attempts) == 1
                ? Reply.Fail(HttpStatusCode.TooManyRequests)(call)
                : Reply.Findings("Completed after a rate limit")(call));
        var harness = new VigilWorkerHarness(server, models);

        await harness.RunAsync(async () =>
        {
            var handle = await harness.StartSpecialistAsync(AgentDefinitions.ThreatIntel, "Anything.");

            (await handle.GetResultAsync()).Findings.Summary.Should().Be("Completed after a rate limit");
            attempts.Should().Be(2);
            var history = await harness.HistoryAsync(handle.Id);
            history.Should().Contain(e => e.ActivityTaskStartedEventAttributes != null && e.ActivityTaskStartedEventAttributes.Attempt == 2);
        });
    }

    [Fact]
    public void Every_tool_in_the_catalog_has_an_activity_and_every_collaborator_exists()
    {
        var catalog = AgentCatalog.CreateDefault();
        // Every allowlisted tool is a read-only activity, or one of the manager's in-workflow tools (manager only): state
        // tools, the question to the analyst and the approval-gated response actions.
        foreach (var definition in catalog.Definitions)
        {
            var allowed = definition.Name == AgentDefinitions.SocManager
                ? ToolCatalog.Names.Concat(ToolNames.ManagerStateTools).Append(ToolNames.RequestHumanInput).Concat(ToolNames.ResponseActionTools).ToHashSet()
                : [.. ToolCatalog.Names];
            definition.Tools.Should().OnlyContain(tool => allowed.Contains(tool), $"{definition.Name} may only use known tools");
        }
        foreach (var definition in catalog.Definitions)
        {
            // Throws for unknown collaborators or missing prompt files.
            catalog.Resolve(definition.Name).Agents.Should().NotBeEmpty();
        }
    }
}
