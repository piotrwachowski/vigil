using System.Xml.Linq;

namespace Vigil.Architecture.Tests;

/// <summary>Reads the project graph straight from the <c>src/*/*.csproj</c> files.</summary>
internal static class SolutionLayout
{
    public static readonly DirectoryInfo RepositoryRoot = FindRepositoryRoot();

    public static string ProjectPath(string projectName) =>
        Path.Combine(RepositoryRoot.FullName, "src", projectName, projectName + ".csproj");

    public static IReadOnlyList<string> SourceProjects() =>
        [.. Directory.GetDirectories(Path.Combine(RepositoryRoot.FullName, "src"))
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(name => File.Exists(ProjectPath(name)))
            .Order(StringComparer.Ordinal)];

    public static IReadOnlyList<string> DirectProjectReferences(string projectName) =>
        [.. Items(projectName, "ProjectReference")
            .Select(include => Path.GetFileNameWithoutExtension(include.Replace('\\', '/')))
            .Order(StringComparer.Ordinal)];

    public static IReadOnlyList<string> PackageReferences(string projectName) =>
        [.. Items(projectName, "PackageReference").Order(StringComparer.Ordinal)];

    public static IReadOnlySet<string> TransitiveProjectReferences(string projectName)
    {
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(DirectProjectReferences(projectName));
        while (pending.TryPop(out var next))
        {
            if (seen.Add(next))
            {
                foreach (var reference in DirectProjectReferences(next))
                {
                    pending.Push(reference);
                }
            }
        }

        return seen;
    }

    private static IEnumerable<string> Items(string projectName, string itemType) =>
        XDocument.Load(ProjectPath(projectName))
            .Descendants(itemType)
            .Select(element => element.Attribute("Include")?.Value)
            .OfType<string>();

    private static DirectoryInfo FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Vigil.slnx")))
            {
                return directory;
            }
        }

        throw new InvalidOperationException("Vigil.slnx not found above " + AppContext.BaseDirectory);
    }
}
