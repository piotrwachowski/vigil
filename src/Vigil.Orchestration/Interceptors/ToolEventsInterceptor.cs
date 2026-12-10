using System.Diagnostics;
using System.Text.Json;
using Temporalio.Activities;
using Temporalio.Worker.Interceptors;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;
using Vigil.Orchestration.Events;

namespace Vigil.Orchestration.Interceptors;

/// <summary>
/// Records every attempt of a tool activity (<c>Vigil.Tools.*</c>) in the event log: <c>TOOL_CALL_START</c> and
/// <c>TOOL_CALL_ERROR</c> per attempt, <c>TOOL_CALL_END</c> once per activity. Event ids derive from workflow id, run id,
/// activity id and attempt, so a tool retried three times yields three starts, two errors and exactly one end.
/// Needs the investigation scope (<see cref="InvestigationContextInterceptor"/> must run first).
/// </summary>
public sealed class ToolEventsInterceptor(IEventLog events, TimeProvider time) : IWorkerInterceptor
{
    public const string ToolActivityPrefix = "Vigil.Tools.";

    public ActivityInboundInterceptor InterceptActivity(ActivityInboundInterceptor nextInterceptor) =>
        new Inbound(nextInterceptor, events, time);

    private sealed class Inbound(ActivityInboundInterceptor next, IEventLog events, TimeProvider time) : ActivityInboundInterceptor(next)
    {
        public override async Task<object?> ExecuteActivityAsync(ExecuteActivityInput input)
        {
            var context = ActivityExecutionContext.Current;
            var info = context.Info;
            if (!info.ActivityType.StartsWith(ToolActivityPrefix, StringComparison.Ordinal) || InvestigationContext.Current is not { } scope)
            {
                return await base.ExecuteActivityAsync(input);
            }

            var id = ActivityEventIds.For(info);
            var tool = info.ActivityType[ToolActivityPrefix.Length..];
            await Append(EventTypes.ToolCallStart, $"{id}#start-{info.Attempt}", new { tool, attempt = info.Attempt, arguments = input.Args });

            var stopwatch = Stopwatch.StartNew();
            object? result;
            try
            {
                result = await base.ExecuteActivityAsync(input);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await Append(EventTypes.ToolCallError, $"{id}#error-{info.Attempt}",
                    new { tool, attempt = info.Attempt, error = exception.GetType().Name, message = exception.Message });
                throw;
            }

            await Append(EventTypes.ToolCallEnd, $"{id}#end",
                new { tool, attempt = info.Attempt, durationMs = stopwatch.ElapsedMilliseconds });
            return result;

            Task Append(string type, string eventId, object payload) => events.AppendAsync(
                [new InvestigationEvent(eventId, scope.InvestigationId, type, tool, time.GetUtcNow(),
                    JsonSerializer.Serialize(payload, WorkflowEvents.Json), info.WorkflowId, Activity.Current?.TraceId.ToString())],
                context.CancellationToken);
        }
    }
}
