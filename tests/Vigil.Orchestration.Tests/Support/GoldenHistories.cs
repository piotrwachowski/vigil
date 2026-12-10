using System.Runtime.CompilerServices;
using Temporalio.Common;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// Golden workflow histories in <c>tests/Vigil.Orchestration.Tests/Histories</c>. Replay tests read them on every gate
/// run. To re-record after an intended workflow change, run the tests with <c>VIGIL_RECORD_HISTORIES=1</c>, then review
/// and commit the files (a changed history means running investigations would not replay: version the workflow instead).
/// The file name is the workflow id (child ids derive from it, so replay needs the original), with <c>/</c> as <c>~</c>.
/// </summary>
public static class GoldenHistories
{
    public const string RecordVariable = "VIGIL_RECORD_HISTORIES";

    public static bool Recording => System.Environment.GetEnvironmentVariable(RecordVariable) == "1";

    public static string Directory { get; } = Path.GetFullPath(Path.Combine(SourceDirectory(), "..", "Histories"));

    public static async Task SaveAsync(WorkflowHistory history)
    {
        ArgumentNullException.ThrowIfNull(history);
        System.IO.Directory.CreateDirectory(Directory);
        await File.WriteAllTextAsync(Path.Combine(Directory, $"{history.Id.Replace('/', '~')}.json"), history.ToJson());
    }

    public static IReadOnlyList<WorkflowHistory> LoadAll() =>
        [.. System.IO.Directory.GetFiles(Directory, "*.json").Order(StringComparer.Ordinal).Select(LoadFile)];

    public static WorkflowHistory Load(string workflowId) =>
        LoadFile(Path.Combine(Directory, $"{workflowId.Replace('/', '~')}.json"));

    private static WorkflowHistory LoadFile(string path) =>
        WorkflowHistory.FromJson(Path.GetFileNameWithoutExtension(path).Replace('~', '/'), File.ReadAllText(path));

    private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
