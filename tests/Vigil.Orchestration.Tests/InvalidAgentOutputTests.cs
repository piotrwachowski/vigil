using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Vigil.Contracts.Events;
using Vigil.Orchestration.Agents;
using Vigil.Orchestration.Tests.Support;
using Vigil.Simulation.Models;
using Vigil.Simulation.Scenarios;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// An agent's answer that does not match the findings schema (here: <c>summary</c> as an array, as a model on a provider
/// that does not enforce the schema produced) is run again, and an agent that keeps answering so fails its run cleanly:
/// the investigation goes on and ends, instead of hanging on a workflow task that fails forever.
/// </summary>
public sealed class InvalidAgentOutputTests(TemporalServerFixture server)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(3);

    [Theory]
    [InlineData("network", "network")]
    [InlineData("threat_context", "threat_intel")]
    public async Task One_answer_off_the_schema_is_asked_again_and_the_investigation_ends_as_usual(string agent, string reporting)
    {
        var models = new MalformingClient(agent, malformedAnswers: 1);

        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), client: models).WaitAsync(Deadline, TestContext.Current.CancellationToken);

        models.Malformed.Should().Be(1);
        run.Outcome.Report.Should().NotBeNull();
        run.Outcome.Findings.Should().Contain(f => f.Agent == reporting);
        run.History.Should().NotContain(e => e.ChildWorkflowExecutionFailedEventAttributes != null);
    }

    [Fact]
    public async Task A_specialist_that_keeps_answering_off_the_schema_fails_its_run_and_the_investigation_ends()
    {
        var models = new MalformingClient("network", malformedAnswers: int.MaxValue);

        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), client: models).WaitAsync(Deadline, TestContext.Current.CancellationToken);

        models.Malformed.Should().Be(AgentFindings.MaxAttempts);
        var failed = run.History.Single(e => e.ChildWorkflowExecutionFailedEventAttributes != null).ChildWorkflowExecutionFailedEventAttributes;
        failed.Failure.ApplicationFailureInfo.Type.Should().Be(AgentFindings.InvalidOutput);
        failed.Failure.ApplicationFailureInfo.NonRetryable.Should().BeTrue();
        run.Outcome.Findings.Should().NotContain(f => f.Agent == "network");
    }

    [Fact]
    public async Task A_sub_agent_that_keeps_answering_off_the_schema_fails_its_tool_call_and_the_investigation_ends()
    {
        var models = new MalformingClient("threat_context", malformedAnswers: int.MaxValue);

        var run = await ScenarioRunner.RunAsync(server, SuspiciousLaptopScenario.Create(), client: models).WaitAsync(Deadline, TestContext.Current.CancellationToken);

        models.Malformed.Should().Be(AgentFindings.MaxAttempts);
        var log = await run.Stores.ReadAsync(run.Outcome.InvestigationId, 0, int.MaxValue, TestContext.Current.CancellationToken);
        log.Select(e => e.Event.Type).Should().Contain(EventTypes.InvestigationCompleted);
    }

    /// <summary>
    /// The worker's scripted models, except that the findings of one agent, as many times as asked,
    /// carry <c>summary</c> as an array.
    /// </summary>
    private sealed class MalformingClient : IChatClient
    {
        private readonly string _agent;
        private readonly int _malformedAnswers;
        private readonly ScriptedChatClient _inner;
        private int _malformed;

        public MalformingClient(string agent, int malformedAnswers)
        {
            _agent = agent;
            _malformedAnswers = malformedAnswers;
            _inner = new ScriptedChatClient(Respond);
        }

        public int Malformed => Volatile.Read(ref _malformed);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            _inner.GetResponseAsync(messages, options, cancellationToken);

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            _inner.GetStreamingResponseAsync(messages, options, cancellationToken);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => _inner.Dispose();

        private ChatResponse Respond(ScriptedTurn turn)
        {
            var response = ScenarioScripts.Respond(turn);
            if (turn.Agent != _agent || response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any()
                || JsonNode.Parse(response.Text) is not JsonObject findings || !findings.ContainsKey("summary"))
            {
                return response;
            }

            if (Interlocked.Increment(ref _malformed) > _malformedAnswers)
            {
                Interlocked.Decrement(ref _malformed);
                return response;
            }

            findings["summary"] = new JsonArray(findings["summary"]!.GetValue<string>());
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, findings.ToJsonString()));
        }
    }
}
