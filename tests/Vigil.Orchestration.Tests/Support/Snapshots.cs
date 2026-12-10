using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// Minimal snapshot testing: the value is serialized to indented JSON and compared with the committed
/// <c>Snapshots/&lt;name&gt;.verified.json</c>. To accept a change, run the tests with <c>VIGIL_UPDATE_SNAPSHOTS=1</c>, review
/// the diff and commit it.
/// </summary>
public static class Snapshots
{
    public const string UpdateVariable = "VIGIL_UPDATE_SNAPSHOTS";

    // Relaxed escaping keeps the markup in packets readable in review (snapshots are files, not HTML).
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static void Match(string name, object value, [CallerFilePath] string callerFile = "")
    {
        var directory = Path.Combine(Path.GetDirectoryName(callerFile)!, "Snapshots");
        var path = Path.Combine(directory, $"{name}.verified.json");
        var actual = JsonSerializer.Serialize(value, Json).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";

        if (Environment.GetEnvironmentVariable(UpdateVariable) == "1")
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(path, actual);
            return;
        }

        File.Exists(path).Should().BeTrue($"snapshot {path} is missing; create it with {UpdateVariable}=1 and review it");
        var expected = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        actual.Should().Be(expected, $"the snapshot {name} changed; if intended, re-record with {UpdateVariable}=1 and review the diff");
    }
}
