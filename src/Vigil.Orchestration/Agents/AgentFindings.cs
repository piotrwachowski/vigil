using System.Text.Json;
using Microsoft.Agents.AI;
using Temporalio.Exceptions;
using Vigil.Contracts.Agents;

namespace Vigil.Orchestration.Agents;

/// <summary>
/// Reads an agent's structured findings. A model can answer in a shape the findings schema does not allow (a provider that
/// does not enforce the schema); reading that answer throws in workflow code, which Temporal would retry as a workflow
/// task without end. Instead the agent is run again, and after <see cref="MaxAttempts"/> answers that do not fit, the run
/// fails with a non-retryable <see cref="InvalidOutput"/> failure.
/// </summary>
public static class AgentFindings
{
    public const int MaxAttempts = 3;

    public const string InvalidOutput = "InvalidAgentOutput";

    public static async Task<SpecialistFindings> RunAsync(
        string agent, AgentRunContext context, Func<Task<AgentResponse<SpecialistFindings>>> run)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(run);
        for (var attempt = 1; ; attempt++)
        {
            var response = await run().ConfigureAwait(true);
            context.AddUsage(response);
            string problem;
            try
            {
                if (response.Result is { } findings)
                {
                    return findings.Normalized(agent);
                }

                problem = "the answer held no findings object";
            }
            catch (JsonException e)
            {
                problem = e.Message;
            }

            if (attempt == MaxAttempts)
            {
                throw new ApplicationFailureException(
                    $"The answer of {agent} did not match the findings schema in {MaxAttempts} attempts: {problem}", InvalidOutput, nonRetryable: true);
            }
        }
    }
}
