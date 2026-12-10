using Temporalio.Activities;
using Temporalio.Api.Common.V1;
using Temporalio.Converters;
using Temporalio.Worker.Interceptors;
using Temporalio.Workflows;
using Vigil.Contracts;

namespace Vigil.Orchestration.Interceptors;

/// <summary>
/// Propagates the <see cref="InvestigationScope"/> of a workflow to every activity it schedules, as the
/// <see cref="InvestigationScope.HeaderName"/> header. Tool activities read it through
/// <see cref="InvestigationContext.Current"/>, so the model never passes (or forges) the investigation or scenario.
/// Deterministic: it only reads the workflow input and adds a header.
/// </summary>
public sealed class InvestigationContextInterceptor : IWorkerInterceptor
{
    public WorkflowInboundInterceptor InterceptWorkflow(WorkflowInboundInterceptor nextInterceptor) =>
        new WorkflowInbound(nextInterceptor);

    public ActivityInboundInterceptor InterceptActivity(ActivityInboundInterceptor nextInterceptor) =>
        new ActivityInbound(nextInterceptor);

    private sealed class WorkflowInbound(WorkflowInboundInterceptor next) : WorkflowInboundInterceptor(next)
    {
        public InvestigationScope? Scope { get; private set; }

        public override void Init(WorkflowOutboundInterceptor outbound) => base.Init(new WorkflowOutbound(outbound, this));

        public override Task<object?> ExecuteWorkflowAsync(ExecuteWorkflowInput input)
        {
            Scope = input.Args.OfType<IInvestigationScoped>()
                .Select(scoped => new InvestigationScope(scoped.InvestigationId, scoped.Scenario))
                .FirstOrDefault();
            return base.ExecuteWorkflowAsync(input);
        }
    }

    private sealed class WorkflowOutbound(WorkflowOutboundInterceptor next, WorkflowInbound owner) : WorkflowOutboundInterceptor(next)
    {
        public override Task<TResult> ScheduleActivityAsync<TResult>(ScheduleActivityInput input) =>
            base.ScheduleActivityAsync<TResult>(owner.Scope is { } scope ? input with { Headers = WithScope(input.Headers, scope) } : input);

        public override Task<TResult> ScheduleLocalActivityAsync<TResult>(ScheduleLocalActivityInput input) =>
            base.ScheduleLocalActivityAsync<TResult>(owner.Scope is { } scope ? input with { Headers = WithScope(input.Headers, scope) } : input);

        private static Dictionary<string, Payload> WithScope(IDictionary<string, Payload>? headers, InvestigationScope scope)
        {
            var result = headers is null ? [] : new Dictionary<string, Payload>(headers);
            result[InvestigationScope.HeaderName] = Workflow.PayloadConverter.ToPayload(scope);
            return result;
        }
    }

    private sealed class ActivityInbound(ActivityInboundInterceptor next) : ActivityInboundInterceptor(next)
    {
        public override async Task<object?> ExecuteActivityAsync(ExecuteActivityInput input)
        {
            if (input.Headers is null || !input.Headers.TryGetValue(InvestigationScope.HeaderName, out var payload))
            {
                return await base.ExecuteActivityAsync(input);
            }

            var previous = InvestigationContext.Current;
            InvestigationContext.Current = ActivityExecutionContext.Current.PayloadConverter.ToValue<InvestigationScope>(payload);
            try
            {
                return await base.ExecuteActivityAsync(input);
            }
            finally
            {
                InvestigationContext.Current = previous;
            }
        }
    }
}

/// <summary>The investigation the current activity runs for (set by <see cref="InvestigationContextInterceptor"/>).</summary>
public static class InvestigationContext
{
    private static readonly AsyncLocal<InvestigationScope?> Scope = new();

    public static InvestigationScope? Current
    {
        get => Scope.Value;
        internal set => Scope.Value = value;
    }

    /// <summary>The current scope, or an error the model sees as a failed tool call.</summary>
    public static InvestigationScope Required =>
        Current ?? throw new InvalidOperationException("This tool runs only inside an investigation (no investigation scope header).");
}
