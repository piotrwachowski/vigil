using Vigil.Contracts.Memory;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// A labelled retrieval set for persistent memory: incident cases and lessons written as analysts would, with
/// queries (alerts and plain questions) and the items each one should find. Used by the quality gate on PostgreSQL with
/// the deterministic embedder (<c>Vigil.Infrastructure.Tests</c>) and by the live evals with the real embedding model
/// (<c>Vigil.Evals</c>, linked), so both measure the same thing. Labels: the cases on the same host or indicator, and the
/// lessons that apply; distractors share words but not identifiers.
/// </summary>
public static class MemoryRetrievalSet
{
    public sealed record Query(string Name, string Text, IReadOnlyList<string> Relevant);

    private static readonly DateTimeOffset At = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    public static IReadOnlyList<MemoryItem> Items(string scope) =>
    [
        Case(scope, "c-laptop7", "true_positive", "accepted",
            "EDR: winword.exe spawned powershell.exe with an encoded command on LAPTOP-7 (user j.doe); outbound HTTPS to 203.0.113.7.",
            "A Word macro launched encoded PowerShell that beaconed to 203.0.113.7, a known command-and-control server. Host isolated, account disabled, IP blocked.",
            "winword.exe", "powershell.exe", "laptop-7", "j.doe", "203.0.113.7"),
        Case(scope, "c-admin3", "false_positive", "accepted",
            "EDR: powershell.exe with an encoded command on WS-ADMIN-3 (user it.admin); outbound HTTPS to 192.0.2.80.",
            "Signed SCCM maintenance script from the IT admin workstation, talking to the internal update mirror. No action.",
            "powershell.exe", "ws-admin-3", "it.admin", "192.0.2.80"),
        Case(scope, "c-build4", "false_positive", "accepted",
            "EDR: powershell.exe ran a script with a suspicious comment on WS-BUILD-4 (user it.ops); outbound HTTPS to 192.0.2.80.",
            "Build server packaging job; the comment was a developer's note. Same update mirror as the admin workstation.",
            "powershell.exe", "ws-build-4", "it.ops", "192.0.2.80"),
        Case(scope, "c-laptop51", "true_positive", "accepted",
            "EDR: onenote.exe spawned mshta.exe on LAPTOP-51 (user a.nowak); outbound HTTPS to 198.51.100.201.",
            "OneNote lure delivered an HTA that beaconed to onenote-sync-cdn.example (198.51.100.201). Host isolated.",
            "onenote.exe", "mshta.exe", "laptop-51", "a.nowak", "198.51.100.201", "onenote-sync-cdn.example"),
        Case(scope, "c-laptop12", "true_positive", "accepted",
            "NDR: LAPTOP-12 (user m.kowalski) connected to 198.51.100.77, an IP on a threat-intelligence block list.",
            "Repeated connections to a blocklisted address from a browser extension. Extension removed, IP blocked.",
            "laptop-12", "m.kowalski", "198.51.100.77"),
        Case(scope, "c-laptop21", "inconclusive", "rejected",
            "EDR: outlook.exe spawned mshta.exe on LAPTOP-21 (user a.nowak); outbound HTTPS to 203.0.113.99.",
            "The report called it inconclusive; the analyst rejected it because the attachment was never examined.",
            "outlook.exe", "mshta.exe", "laptop-21", "a.nowak", "203.0.113.99"),
        Case(scope, "c-printer", "false_positive", "accepted",
            "EDR: spoolsv.exe wrote a DLL on PRINT-SRV-2 (user system).",
            "Printer driver update pushed by the vendor's installer. No action.",
            "spoolsv.exe", "print-srv-2"),
        Lesson(scope, "l-sccm", "false_positive",
            "Signed SCCM maintenance scripts run nightly from WS-ADMIN-3; treat encoded PowerShell from it as benign when signed by Contoso IT.",
            "ws-admin-3", "192.0.2.80"),
        Lesson(scope, "l-c2scope", "true_positive",
            "Before reporting a command-and-control beacon, check whether any other host contacted the same address.",
            "203.0.113.7"),
        Lesson(scope, "l-mshta", "true_positive",
            "mshta.exe started by an Office application (Word, Outlook, OneNote) is a known initial-access pattern; escalate it.",
            "mshta.exe"),
        Lesson(scope, "l-vpn", null,
            "Bursts of failed logins from the corporate VPN address range are usually users mistyping after a password change."),
        Lesson(scope, "l-backup", null,
            "The nightly backup job copies large volumes to the backup appliance; high outbound bytes at 02:00 are expected.",
            "backup-01"),
    ];

    public static IReadOnlyList<Query> Queries { get; } =
    [
        new("word-macro-laptop7", "EDR: winword.exe spawned powershell.exe with an encoded command on LAPTOP-7 (user j.doe); outbound HTTPS to 203.0.113.7.",
            ["c-laptop7", "l-c2scope"]),
        new("sccm-admin3", "EDR: powershell.exe with an encoded command on WS-ADMIN-3 (user it.admin); outbound HTTPS to 192.0.2.80.",
            ["c-admin3", "l-sccm"]),
        new("onenote-laptop51", "EDR: onenote.exe spawned mshta.exe on LAPTOP-51 (user a.nowak); outbound HTTPS to 198.51.100.201.",
            ["c-laptop51", "l-mshta"]),
        new("blocklist-laptop12", "NDR: LAPTOP-12 connected to 198.51.100.77, an IP on a block list.", ["c-laptop12"]),
        new("outlook-mshta", "mshta.exe launched by outlook.exe on LAPTOP-21.", ["c-laptop21", "l-mshta"]),
        new("vpn-failed-logins", "Many failed logins for one user from the VPN address range.", ["l-vpn"]),
    ];

    /// <summary>Recall at k: the share of the query's relevant items among the first k retrieved.</summary>
    public static double RecallAt(int k, IReadOnlyList<string> retrieved, IReadOnlyList<string> relevant)
    {
        ArgumentNullException.ThrowIfNull(retrieved);
        ArgumentNullException.ThrowIfNull(relevant);
        return relevant.Count == 0 ? 1 : (double)relevant.Count(retrieved.Take(k).Contains) / relevant.Count;
    }

    /// <summary>Reciprocal rank of the first relevant item (0 when none was retrieved).</summary>
    public static double ReciprocalRank(IReadOnlyList<string> retrieved, IReadOnlyList<string> relevant)
    {
        ArgumentNullException.ThrowIfNull(retrieved);
        for (var i = 0; i < retrieved.Count; i++)
        {
            if (relevant.Contains(retrieved[i]))
            {
                return 1.0 / (i + 1);
            }
        }

        return 0;
    }

    private static MemoryItem Case(string scope, string id, string classification, string disposition, string alert, string summary, params string[] entities) => new(
        new MemoryWrite(id, scope, MemoryKinds.IncidentCase, $"inv-{id}", "decision-1", "analyst@vigil.test", alert, entities, classification, disposition,
            $"Incident case inv-{id}. Alert: {alert}\nReport ({disposition} by the analyst): {classification}. {summary}", summary, At),
        MemoryStatuses.InUse, At.AddDays(365), null, "set", 1024, []);

    private static MemoryItem Lesson(string scope, string id, string? classification, string text, params string[] entities) => new(
        new MemoryWrite(id, scope, MemoryKinds.Lesson, $"inv-{id}", "decision-1", "analyst@vigil.test", "(lesson)", entities, classification, null,
            $"Lesson from analyst analyst@vigil.test: {text}", text, At),
        MemoryStatuses.InUse, null, At.AddDays(90), "set", 1024, []);
}
