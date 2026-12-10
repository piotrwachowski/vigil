namespace Vigil.Architecture.Tests;

/// <summary>Dependency rules between the projects, checked on the project graph (transitively).</summary>
public sealed class ProjectDependencyTests
{
    [Fact]
    public void Api_never_references_Agents_or_Orchestration_even_transitively()
    {
        // Thin client: prompts, tools and model credentials live only on the worker.
        SolutionLayout.TransitiveProjectReferences("Vigil.Api")
            .Should().NotContain(["Vigil.Agents", "Vigil.Orchestration", "Vigil.Worker", "Vigil.Simulation"]);
    }

    [Fact]
    public void Api_references_only_Contracts_Infrastructure_and_ServiceDefaults()
    {
        SolutionLayout.DirectProjectReferences("Vigil.Api")
            .Should().BeEquivalentTo(["Vigil.Contracts", "Vigil.Infrastructure", "Vigil.ServiceDefaults"]);
    }

    [Fact]
    public void The_migration_job_references_only_Infrastructure_and_ServiceDefaults()
    {
        // It holds the schema owner's credentials and nothing else: no agents, prompts, tools or model clients.
        SolutionLayout.DirectProjectReferences("Vigil.MigrationService")
            .Should().BeEquivalentTo(["Vigil.Infrastructure", "Vigil.ServiceDefaults"]);
        SolutionLayout.TransitiveProjectReferences("Vigil.MigrationService")
            .Should().NotContain(["Vigil.Agents", "Vigil.Orchestration", "Vigil.Worker", "Vigil.Simulation"]);
    }

    [Fact]
    public void Contracts_has_no_project_or_package_references()
    {
        SolutionLayout.DirectProjectReferences("Vigil.Contracts").Should().BeEmpty();
        SolutionLayout.PackageReferences("Vigil.Contracts").Should().BeEmpty();
    }

    [Fact]
    public void Domain_has_no_project_or_package_references()
    {
        SolutionLayout.DirectProjectReferences("Vigil.Domain").Should().BeEmpty();
        SolutionLayout.PackageReferences("Vigil.Domain").Should().BeEmpty();
    }

    [Theory]
    [InlineData("Vigil.Domain")]
    [InlineData("Vigil.Contracts")]
    [InlineData("Vigil.Agents")]
    [InlineData("Vigil.Orchestration")]
    [InlineData("Vigil.Simulation")]
    public void Inner_layers_do_not_reference_hosts_or_infrastructure(string project)
    {
        SolutionLayout.TransitiveProjectReferences(project)
            .Should().NotContain(["Vigil.Infrastructure", "Vigil.Api", "Vigil.Worker", "Vigil.AppHost", "Vigil.ServiceDefaults"]);
    }

    [Fact]
    public void No_project_references_the_AppHost()
    {
        foreach (var project in SolutionLayout.SourceProjects())
        {
            SolutionLayout.DirectProjectReferences(project)
                .Should().NotContain("Vigil.AppHost", because: $"{project} must not depend on the AppHost");
        }
    }
}
