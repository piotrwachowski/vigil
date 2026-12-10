using Vigil.Contracts.Telemetry;

namespace Vigil.Simulation.Scenarios;

/// <summary>
/// True positive. Repeated failed logins, then a successful one; Word opens a macro document and spawns encoded
/// PowerShell that sends 1.2 MB to an IP behind a recently registered look-alike domain used by an invoice-lure campaign.
/// Synthetic data only (RFC 5737 addresses, <c>.example</c> domains).
/// </summary>
public static class SuspiciousLaptopScenario
{
    public const string Name = "suspicious-laptop";
    public const string Host = "LAPTOP-7";
    public const string User = "j.doe";
    public const string AttackerIp = "198.51.100.23";
    public const string CommandAndControlIp = "203.0.113.7";
    public const string CommandAndControlDomain = "update-cdn-sync.example";

    public const string Alert =
        "EDR: winword.exe spawned powershell.exe with an encoded command on LAPTOP-7 (user j.doe); outbound HTTPS to 203.0.113.7. " +
        "Earlier: several failed logins for j.doe.";

    private static readonly DateTimeOffset Start = new(2026, 11, 30, 8, 55, 0, TimeSpan.Zero);

    public static Scenario Create() => new(
        Name,
        Alert,
        Classifications.TruePositive,
        AuthEvents:
        [
            .. Enumerable.Range(1, 6).Select(i => new AuthEvent(
                $"ev-auth-{i:000}", Start.AddSeconds(i * 20), Host, User, "failure", AttackerIp)),
            new AuthEvent("ev-auth-007", Start.AddMinutes(3), Host, User, "success", AttackerIp),
        ],
        ProcessEvents:
        [
            new ProcessEvent("ev-proc-001", Start.AddMinutes(4), Host, User, "winword.exe",
                "\"WINWORD.EXE\" /n \"C:\\Users\\j.doe\\Downloads\\invoice-2026-11.docm\"", "explorer.exe"),
            new ProcessEvent("ev-proc-002", Start.AddMinutes(5), Host, User, "powershell.exe",
                "powershell.exe -NoProfile -WindowStyle Hidden -EncodedCommand SQBFAFgAIAAoAE4AZQB3AC0ATwBiAGoAZQBjAHQA", "winword.exe"),
        ],
        NetworkConnections:
        [
            new NetworkConnection("ev-net-001", Start.AddMinutes(5).AddSeconds(4), Host, "powershell.exe", CommandAndControlIp, 443, 1_248_512, CommandAndControlDomain),
            new NetworkConnection("ev-net-002", Start.AddMinutes(6), Host, "chrome.exe", "192.0.2.80", 443, 18_204, "intranet.example"),
        ],
        Indicators:
        [
            new IndicatorReport("ev-intel-001", CommandAndControlIp, "ipv4", "suspicious", ["recently-registered-hosting", "beaconing-pattern"],
                "2026-11-28", "synthetic-intel"),
            new IndicatorReport("ev-intel-002", AttackerIp, "ipv4", "malicious", ["password-spraying"], "2026-10-02", "synthetic-intel"),
        ],
        PassiveDns: [new PassiveDnsRecord("ev-pdns-001", CommandAndControlIp, [CommandAndControlDomain])],
        Assets:
        [
            new Asset("ev-asset-001", Host, "host", User, "medium", "Windows 11 laptop; EDR in detect-only mode; patched 2026-11-12."),
            new Asset("ev-asset-002", User, "user", "Finance", "high", "Finance analyst with access to the payments system."),
        ],
        ThreatContexts:
        [
            new ThreatContext("ev-tctx-001", CommandAndControlDomain, "Invoice-lure macro campaign",
                ["T1566.001", "T1059.001", "T1071.001"],
                "Look-alike update domain registered 2026-11-27; used as command-and-control in a macro phishing campaign against finance teams."),
        ]);
}
