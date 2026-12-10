using Temporalio.Workflows;
using Vigil.Contracts;
using Vigil.Orchestration.Workflows;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// The API calls the investigation workflow by name (<see cref="WorkflowNames"/>; it never references workflow code).
/// These names must be exactly what Temporal derives from the workflow's attributes.
/// </summary>
public sealed class WorkflowNamesTests
{
    private static readonly WorkflowDefinition Definition = WorkflowDefinition.Create<InvestigationWorkflow>();

    [Fact]
    public void The_workflow_type_name_matches() => Definition.Name.Should().Be(WorkflowNames.Investigation);

    [Fact]
    public void The_memory_curation_workflow_name_matches() =>
        WorkflowDefinition.Create<MemoryCurationWorkflow>().Name.Should().Be(WorkflowNames.MemoryCuration);

    [Theory]
    [InlineData(WorkflowNames.Updates.Open)]
    [InlineData(WorkflowNames.Updates.DecideAction)]
    [InlineData(WorkflowNames.Updates.ProvideInformation)]
    [InlineData(WorkflowNames.Updates.SubmitReview)]
    public void Every_update_name_exists(string update) => Definition.Updates.Keys.Should().Contain(update);

    [Theory]
    [InlineData(WorkflowNames.Queries.GetStatus)]
    [InlineData(WorkflowNames.Queries.GetState)]
    [InlineData(WorkflowNames.Queries.GetHumanTasks)]
    public void Every_query_name_exists(string query) => Definition.Queries.Keys.Should().Contain(query);
}
