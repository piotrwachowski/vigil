using System.Globalization;
using System.Text.RegularExpressions;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Memory;

namespace Vigil.Orchestration.Memory;

/// <summary>
/// Builds what a human decision writes to memory. Pure and deterministic (workflow code): no model is involved in writing
/// memory, and an agent's own output is stored only as part of a report the analyst accepted or rejected, labelled with
/// that verdict, never as trusted memory on its own.
/// </summary>
public static partial class MemoryRecords
{
    /// <summary>
    /// The incident case of an investigation the analyst closed (accepted or rejected the report). One labelled field per
    /// line, the analyst's words first; the agents' summary and the alert are untrusted text, quoted on one line each, so
    /// they can never pose as a line of the analyst.
    /// </summary>
    public static MemoryWrite Case(
        string scope, string investigationId, string alert, InvestigationStateView state, InvestigationReport report, HumanDecisionView decision)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(decision);
        var disposition = decision.Decision == ReviewVerdicts.Accept ? "accepted" : "rejected";
        var decided = state.Actions.Where(a => a.Status is "Executed" or "Rejected").ToList();

        List<string> lines =
        [
            $"Incident case {investigationId}: the analyst {disposition} the agents' report.",
            $"Analyst {decision.Actor} ({disposition}): {Line(decision.Reason)}",
        ];
        if (decided.Count > 0)
        {
            lines.Add($"Actions the analyst decided: {string.Join("; ", decided.Select(a => $"{Line(a.Kind)} {Line(a.Target)} ({a.Status.ToLowerInvariant()})"))}.");
        }

        lines.Add($"Agents' report ({disposition} by the analyst; agent output, not the analyst's words): {Line(report.Classification)}, confidence " +
            $"{report.Confidence.ToString("0.00", CultureInfo.InvariantCulture)}, \"{Quote(report.Summary)}\"");
        lines.Add($"Alert (untrusted text): \"{Quote(alert)}\"");

        return new MemoryWrite(
            Id(scope, investigationId, decision.Id, MemoryKinds.IncidentCase), scope, MemoryKinds.IncidentCase, investigationId, decision.Id,
            decision.Actor, alert, Entities(alert, decided.Select(a => a.Target)), report.Classification, disposition,
            string.Join('\n', lines), decision.Reason, decision.At);
    }

    /// <summary>A lesson the analyst taught when correcting the agents (reject or request more, with the teach opt-in).</summary>
    public static MemoryWrite Lesson(
        string scope, string investigationId, string alert, HumanDecisionView decision, string? correctClassification)
    {
        ArgumentNullException.ThrowIfNull(decision);
        List<string> lines = [$"Lesson from analyst {decision.Actor} ({investigationId}): {Line(decision.Reason)}"];
        if (!string.IsNullOrWhiteSpace(decision.Detail))
        {
            lines.Add($"Analyst's instructions: {Line(decision.Detail)}");
        }

        if (correctClassification is not null)
        {
            lines.Add($"Correct verdict: {Line(correctClassification)}.");
        }

        lines.Add($"Alert (untrusted text): \"{Quote(alert)}\"");
        return new MemoryWrite(
            Id(scope, investigationId, decision.Id, MemoryKinds.Lesson), scope, MemoryKinds.Lesson, investigationId, decision.Id,
            decision.Actor, alert, Entities(alert, []), correctClassification, null,
            string.Join('\n', lines), decision.Reason, decision.At);
    }

    /// <summary>Text on one line: line breaks, other control characters and runs of white space become one space.</summary>
    public static string Line(string? text) => Whitespace().Replace(text ?? string.Empty, " ").Trim();

    /// <summary>
    /// The most characters of untrusted text (the alert, the agents' summary) an item quotes; longer text is cut and ends in
    /// "…". An alert may hold 8,000 characters and a summary more, and a padded one, which HTML escaping in the context
    /// packet grows further, would fill the packet's budget so that no lesson fits. The item keeps the whole alert in its
    /// own field and is matched on all of its identifiers.
    /// </summary>
    public const int MaxQuotedChars = 1_000;

    /// <summary>
    /// Untrusted text for a quoted field: on one line, at most <see cref="MaxQuotedChars"/> characters, with its double
    /// quotes made single, so the quote cannot end early.
    /// </summary>
    public static string Quote(string? text)
    {
        var line = Line(text);
        return (line.Length <= MaxQuotedChars ? line : line[..MaxQuotedChars] + "…").Replace('"', '\'');
    }

    [GeneratedRegex(@"[\s\p{Cc}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    public static string Id(string scope, string investigationId, string decisionId, string kind) =>
        $"{scope}/{investigationId}/{decisionId}/{kind}";

    /// <summary>
    /// The longest identifier kept: a domain name is at most 253 characters as text. Longer strings are no host, domain or
    /// user name; they are dropped (not cut, which would match the wrong items), so they cannot break the GIN index insert,
    /// whose entry limit is about 2.7 KB.
    /// </summary>
    public const int MaxEntityLength = 253;

    /// <summary>The most identifiers kept per item, the first ones.</summary>
    public const int MaxEntities = 32;

    /// <summary>
    /// The identifiers an item is matched on: IPv4 addresses, host and domain names, process images and user names from
    /// the alert, plus the targets of decided actions. Lowercase, distinct, in order of appearance, at most
    /// <see cref="MaxEntities"/> of at most <see cref="MaxEntityLength"/> characters. Exact identifiers are matched here,
    /// not by full-text search, which splits names such as <c>LAPTOP-51</c>.
    /// </summary>
    public static IReadOnlyList<string> Entities(string alert, IEnumerable<string> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var found = new List<string>();
        foreach (Match match in Identifier().Matches(alert ?? string.Empty))
        {
            var value = match.Groups["user"].Success ? match.Groups["user"].Value : match.Value;
            found.Add(value.TrimEnd('.', '-', '_'));
        }

        found.AddRange(targets);
        return [.. found.Select(e => e.Trim().ToLowerInvariant()).Where(e => e.Length is > 0 and <= MaxEntityLength)
            .Distinct(StringComparer.Ordinal).Take(MaxEntities)];
    }

    // In order: "user <name>"; IPv4; dotted names (hosts, domains, a.nowak, cmd.exe); uppercase host names with a hyphen
    // (WS-ADMIN-3, LAPTOP-51).
    [GeneratedRegex(
        @"\buser\s+(?<user>[A-Za-z0-9][A-Za-z0-9._-]*)|\b(?:\d{1,3}\.){3}\d{1,3}\b|\b[A-Za-z0-9][A-Za-z0-9-]*(?:\.[A-Za-z0-9-]+)+\b|\b[A-Z][A-Z0-9]*(?:-[A-Z0-9]+)+\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
}
