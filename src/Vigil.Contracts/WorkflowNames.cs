namespace Vigil.Contracts;

/// <summary>
/// Temporal names of the investigation workflow and its handlers. The API calls them by name (it never references the
/// workflow code); a test in <c>Vigil.Orchestration.Tests</c> checks they match the workflow's attributes.
/// </summary>
public static class WorkflowNames
{
    public const string Investigation = "InvestigationWorkflow";

    /// <summary>A person takes a memory item out of use or puts it back; one short workflow per change.</summary>
    public const string MemoryCuration = "MemoryCurationWorkflow";

    public static class Updates
    {
        /// <summary>Update-with-Start target: completes once the investigation is registered.</summary>
        public const string Open = "Open";

        public const string DecideAction = "DecideAction";

        public const string ProvideInformation = "ProvideInformation";

        public const string SubmitReview = "SubmitReview";
    }

    public static class Queries
    {
        public const string GetStatus = "GetStatus";

        public const string GetState = "GetState";

        public const string GetHumanTasks = "GetHumanTasks";
    }

    /// <summary>Error type of a human decision the workflow refused (Update validator or handler).</summary>
    public const string InvalidHumanDecision = "InvalidHumanDecision";

    /// <summary>Failure type of an investigation started with carried-over state that no continue-as-new produced.</summary>
    public const string ForgedCarry = "ForgedCarry";

    /// <summary>
    /// Failure type of an investigation whose id the registry already holds for another investigation (one Temporal no
    /// longer knows, e.g. after its retention or a dev server restart): it fails before writing anything.
    /// </summary>
    public const string InvestigationExists = "InvestigationExists";

    /// <summary>Error type of a memory status change the worker refused (unknown item, or a lesson that still contradicts one in use).</summary>
    public const string InvalidMemoryChange = "InvalidMemoryChange";

    /// <summary>Error type of a memory status change naming an item that is not in the scope.</summary>
    public const string UnknownMemoryItem = "UnknownMemoryItem";
}
