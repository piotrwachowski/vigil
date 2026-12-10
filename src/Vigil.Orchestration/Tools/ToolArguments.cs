using System.Text.Json;

namespace Vigil.Orchestration.Tools;

/// <summary>Reads tool-call arguments as the model sent them (JSON elements, or plain values in tests).</summary>
internal static class ToolArguments
{
    public static string? String(IDictionary<string, object?>? arguments, string name) =>
        arguments is not null && arguments.TryGetValue(name, out var raw) ? raw switch
        {
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement { ValueKind: JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } element => element.GetRawText(),
            string text => text,
            _ => null,
        } : null;

    /// <summary>A list of strings; a single string counts as a one-item list.</summary>
    public static IReadOnlyList<string> Strings(IDictionary<string, object?>? arguments, string name) =>
        arguments is not null && arguments.TryGetValue(name, out var raw) ? raw switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } element =>
                [.. element.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!)],
            JsonElement { ValueKind: JsonValueKind.String } element => [element.GetString()!],
            IEnumerable<string> items => [.. items],
            string text => [text],
            _ => [],
        } : [];
}
