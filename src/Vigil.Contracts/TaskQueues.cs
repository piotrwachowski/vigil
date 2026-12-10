namespace Vigil.Contracts;

/// <summary>Temporal task queue names shared by the API (client) and the worker.</summary>
public static class TaskQueues
{
    /// <summary>Investigation workflows, specialist child workflows and their tool activities.</summary>
    public const string Investigations = "vigil-investigations";

    /// <summary>
    /// The queue for model calls of the workflows on <paramref name="workflowQueue"/>. Model calls get their own queue so
    /// that one queue-wide rate limit protects the model provider.
    /// </summary>
    public static string ModelsFor(string workflowQueue) => $"{workflowQueue}-models";
}
