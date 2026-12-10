using System.Text.Json;
using System.Text.RegularExpressions;
using Vigil.Orchestration.Tests.Evals;

namespace Vigil.Evals;

/// <summary>
/// Where eval runs keep their data. Raw results (the MEAI result store, judge cache, trial records, run summaries) stay
/// local under <c>artifacts/evals</c> (git-ignored); baselines per served build are committed in
/// <c>tests/Vigil.Evals/Baselines</c>.
/// </summary>
internal sealed partial class EvalStorage
{
    /// <summary>Set to 1 to append this run to its served build's baseline (review the diff, like the other recorders).</summary>
    public const string RecordVariable = "VIGIL_RECORD_EVAL_BASELINE";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private EvalStorage(string root) => Root = root;

    public string Root { get; }

    public string Store => Path.Combine(Root, "artifacts", "evals", "store");

    public string Baselines => Path.Combine(Root, "tests", "Vigil.Evals", "Baselines");

    public static bool Recording => Environment.GetEnvironmentVariable(RecordVariable) == "1";

    public static EvalStorage Find()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Vigil.slnx")))
            {
                return new EvalStorage(directory.FullName);
            }
        }

        throw new InvalidOperationException($"No Vigil.slnx above {AppContext.BaseDirectory}.");
    }

    /// <summary>A trial's full record (outcome, events, artifacts): re-gradable without re-running, and readable as a transcript.</summary>
    public string Trial(string execution, string task, int trial) =>
        Ensure(Path.Combine(Root, "artifacts", "evals", "trials", execution, $"{task}-{trial}.json"));

    public string Summary(string execution) => Ensure(Path.Combine(Root, "artifacts", "evals", "runs", $"{execution}.json"));

    public async Task<EvalBaseline?> LoadBaselineAsync(string servedModel, CancellationToken cancellationToken)
    {
        var path = BaselinePath(servedModel);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<EvalBaseline>(await File.ReadAllTextAsync(path, cancellationToken), Json)
            : null;
    }

    public async Task AppendToBaselineAsync(string servedModel, BaselineRun run, CancellationToken cancellationToken)
    {
        var existing = await LoadBaselineAsync(servedModel, cancellationToken);
        var baseline = new EvalBaseline(servedModel, [.. existing?.Runs ?? [], run]);
        await File.WriteAllTextAsync(Ensure(BaselinePath(servedModel)), JsonSerializer.Serialize(baseline, Json) + "\n", cancellationToken);
    }

    private string BaselinePath(string servedModel) => Path.Combine(Baselines, $"{Unsafe().Replace(servedModel, "_")}.json");

    private static string Ensure(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    [GeneratedRegex("[^A-Za-z0-9._-]", RegexOptions.CultureInvariant)]
    private static partial Regex Unsafe();
}
