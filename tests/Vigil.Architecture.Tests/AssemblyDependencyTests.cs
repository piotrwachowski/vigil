using ArchUnitNET.Fluent;
using ArchUnitNET.Loader;
using static ArchUnitNET.Fluent.ArchRuleDefinition;
using Assembly = System.Reflection.Assembly;

namespace Vigil.Architecture.Tests;

/// <summary>Dependency rules checked on compiled assemblies (type level with ArchUnitNET, reference level with reflection).</summary>
public sealed class AssemblyDependencyTests
{
    private static readonly Assembly ApiAssembly = Assembly.Load("Vigil.Api");
    private static readonly Assembly ContractsAssembly = Assembly.Load("Vigil.Contracts");
    private static readonly Assembly DomainAssembly = Assembly.Load("Vigil.Domain");

    private static readonly ArchUnitNET.Domain.Architecture Architecture = new ArchLoader()
        .LoadAssemblies(ApiAssembly, ContractsAssembly, DomainAssembly)
        .Build();

    /// <summary>Assembly-name prefixes that count as infrastructure for the domain.</summary>
    private static readonly string[] InfrastructurePrefixes =
    [
        "Microsoft.EntityFrameworkCore", "Npgsql", "Temporalio", "Microsoft.Agents", "Microsoft.Extensions.AI",
        "Microsoft.AspNetCore", "Microsoft.Extensions.Hosting", "Microsoft.Extensions.DependencyInjection",
        "Aspire", "OpenTelemetry", "System.Net.Http", "Vigil.",
    ];

    private const string ApiForbiddenNamespaces =
        @"^(Vigil\.(Agents|Orchestration|Worker|Simulation)|Microsoft\.Agents|Microsoft\.Extensions\.AI)(\..*)?$";

    private const string DomainForbiddenNamespaces =
        @"^(Microsoft\.EntityFrameworkCore|Npgsql|Temporalio|Microsoft\.Agents|Microsoft\.Extensions\.AI|Microsoft\.AspNetCore|Vigil\.(Infrastructure|Orchestration|Agents|Api|Worker))(\..*)?$";

    [Fact]
    public void Contracts_depends_on_nothing_but_the_BCL()
    {
        ReferencedAssemblyNames(ContractsAssembly).Should().OnlyContain(name => IsBcl(name));
    }

    [Fact]
    public void Domain_has_no_infrastructure_dependencies()
    {
        ReferencedAssemblyNames(DomainAssembly)
            .Should().NotContain(name => InfrastructurePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)));
    }

    [Fact]
    public void Api_types_do_not_depend_on_agent_or_orchestration_namespaces()
    {
        var rule = Types().That().ResideInAssembly(ApiAssembly)
            .Should().NotDependOnAnyTypesThat().ResideInNamespaceMatching(ApiForbiddenNamespaces);

        AssertNoViolations(rule);
    }

    [Fact]
    public void Domain_types_do_not_depend_on_infrastructure_namespaces()
    {
        var rule = Types().That().ResideInAssembly(DomainAssembly)
            .Should().NotDependOnAnyTypesThat().ResideInNamespaceMatching(DomainForbiddenNamespaces);

        AssertNoViolations(rule);
    }

    private static void AssertNoViolations(IArchRule rule)
    {
        var violations = rule.Evaluate(Architecture)
            .Where(result => !result.Passed)
            .Select(result => result.Description)
            .ToList();

        violations.Should().BeEmpty(because: rule.Description);
    }

    private static IEnumerable<string> ReferencedAssemblyNames(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(name => name.Name ?? string.Empty);

    private static bool IsBcl(string name) =>
        name is "netstandard" or "mscorlib" || name.StartsWith("System", StringComparison.Ordinal);
}
