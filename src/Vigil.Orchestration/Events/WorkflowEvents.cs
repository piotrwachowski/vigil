using System.Text.Json;
using Temporalio.Workflows;
using Vigil.Contracts.Events;
using Vigil.Orchestration.Activities;
using Vigil.Orchestration.Workflows;

namespace Vigil.Orchestration.Events;

/// <summary>
/// Workflow-side event buffer. Events get deterministic ids (<c>workflowId@runId#n</c>) and workflow time, and are
/// written by the <c>Vigil.Events.Emit</c> local activity at step boundaries (idempotent, so a retried or replayed
/// flush never duplicates an event). Workflow code only; deterministic.
/// </summary>
public sealed class WorkflowEvents(string investigationId)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly List<InvestigationEvent> _pending = [];
    private Temporalio.Workflows.Mutex? _flush; // created on first flush: a workflow mutex exists only inside a workflow
    private int _sequence;

    public string InvestigationId { get; } = investigationId;

    public void Add(string type, string actor, object payload)
    {
        _sequence++;
        _pending.Add(new InvestigationEvent(
            $"{Workflow.Info.WorkflowId}@{Workflow.Info.RunId}#{_sequence}",
            InvestigationId,
            type,
            actor,
            Workflow.UtcNow,
            Storable(JsonSerializer.Serialize(payload, Json)),
            Workflow.Info.WorkflowId));
    }

    /// <summary>What replaces a NUL character in an event: U+FFFD, the Unicode replacement character.</summary>
    public const char NulReplacement = '�';

    /// <summary>
    /// The payload with every NUL character in its strings replaced by <see cref="NulReplacement"/>: PostgreSQL's
    /// <c>jsonb</c> rejects <c>\u0000</c>, and model text holding one would fail the event write and the workflow with it.
    /// The JSON writer escapes every control character, so a NUL can only appear as that escape; the payload is
    /// rewritten through the DOM only then (an escaped backslash before <c>u0000</c> is text, which a string replace would break).
    /// </summary>
    public static string Storable(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (!json.Contains("\\u0000", StringComparison.Ordinal))
        {
            return json;
        }

        var node = System.Text.Json.Nodes.JsonNode.Parse(json);
        return node is null ? json : WithoutNul(node).ToJsonString(Json);
    }

    private static System.Text.Json.Nodes.JsonNode WithoutNul(System.Text.Json.Nodes.JsonNode node)
    {
        switch (node)
        {
            case System.Text.Json.Nodes.JsonObject obj:
                var properties = obj.ToList();
                obj.Clear();
                foreach (var (name, value) in properties)
                {
                    obj[name.Replace('\0', NulReplacement)] = value is null ? null : WithoutNul(value);
                }

                return obj;
            case System.Text.Json.Nodes.JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is { } item)
                    {
                        var replaced = WithoutNul(item);
                        if (!ReferenceEquals(replaced, item))
                        {
                            array[i] = replaced;
                        }
                    }
                }

                return array;
            case System.Text.Json.Nodes.JsonValue value when value.GetValueKind() == JsonValueKind.String:
                var text = value.GetValue<string>();
                return text.Contains('\0', StringComparison.Ordinal)
                    ? System.Text.Json.Nodes.JsonValue.Create(text.Replace('\0', NulReplacement))
                    : value;
            default:
                return node;
        }
    }

    /// <summary>
    /// Writes the buffered events (no-op when there are none). Flushes run one at a time, so concurrent coroutines (parallel
    /// tool calls, Update handlers) still append in the order the events were added.
    /// </summary>
    public async Task FlushAsync()
    {
        if (_pending.Count == 0)
        {
            return;
        }

        _flush ??= new Temporalio.Workflows.Mutex();
        await _flush.WaitOneAsync().ConfigureAwait(true);
        try
        {
            if (_pending.Count == 0)
            {
                return;
            }

            // The batch leaves the buffer only once it is written: a write that fails for good (after its retries) keeps
            // the events for the next flush instead of losing them. Events added meanwhile follow it.
            List<InvestigationEvent> batch = [.. _pending];
            await Workflow.ExecuteLocalActivityAsync(
                (InvestigationActivities a) => a.EmitAsync(batch),
                WorkflowDefaults.LocalWrites).ConfigureAwait(true);
            _pending.RemoveRange(0, batch.Count);
        }
        finally
        {
            _flush.ReleaseMutex();
        }
    }

    public async Task EmitAsync(string type, string actor, object payload)
    {
        Add(type, actor, payload);
        await FlushAsync().ConfigureAwait(true);
    }
}
