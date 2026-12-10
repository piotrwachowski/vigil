using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vigil.Domain;

/// <summary>
/// What a response action may target, and how its provenance is checked. The kinds are the containment actions
/// (<c>isolate_host</c>, <c>disable_account</c>, <c>block_ip</c>). A target must have the syntax of its entity (host name,
/// account name, IP address), and a cited evidence record (the JSON a read-only tool returned) must carry it as the
/// exact value of one of the entity fields for that kind. Free text inside a record (a command line, an intel tag, asset
/// details) never vouches for a target, so text planted in telemetry cannot point an action at an arbitrary system.
/// </summary>
public static partial class ResponseActionTargets
{
    public const string IsolateHost = "isolate_host";
    public const string DisableAccount = "disable_account";
    public const string BlockIp = "block_ip";

    public static IReadOnlyList<string> Kinds { get; } = [IsolateHost, DisableAccount, BlockIp];

    /// <summary>The entity fields per kind; <c>name</c> counts only on an asset record of the matching <c>kind</c>.</summary>
    // Stryker disable once all : a static initializer runs once per test host, so the MTP runner cannot test its mutants
    private static readonly Dictionary<string, (string Entity, string[] Fields, string? AssetKind)> Rules = new(StringComparer.Ordinal)
    {
        [IsolateHost] = ("host", ["host"], "host"),
        [DisableAccount] = ("account", ["user"], "user"),
        [BlockIp] = ("IP address", ["destinationIp", "sourceIp", "indicator"], null),
    };

    public static string Entity(string kind) => Rules.TryGetValue(kind, out var rule) ? rule.Entity : "target";

    /// <summary>Why <paramref name="target"/> cannot be a target of <paramref name="kind"/>, or null when its syntax fits.</summary>
    public static string? Check(string kind, string target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return kind switch
        {
            IsolateHost when !HostName().IsMatch(target) => $"'{target}' is not a host name.",
            DisableAccount when !AccountName().IsMatch(target) => $"'{target}' is not an account name.",
            BlockIp when !IPAddress.TryParse(target, out _) => $"'{target}' is not an IP address.",
            IsolateHost or DisableAccount or BlockIp => null,
            _ => $"'{kind}' is not a response action; allowed: {string.Join(", ", Kinds)}.",
        };
    }

    /// <summary>True when the evidence record <paramref name="content"/> names <paramref name="target"/> in an entity field for <paramref name="kind"/>.</summary>
    public static bool Names(string kind, string content, string target)
    {
        if (!Rules.TryGetValue(kind, out var rule) || string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var record = document.RootElement;
            if (rule.Fields.Any(field => Is(record, field, target)))
            {
                return true;
            }

            return rule.AssetKind is { } assetKind && Is(record, "kind", assetKind) && Is(record, "name", target);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool Is(JsonElement record, string field, string value) =>
        record.TryGetProperty(field, out var property)
        && property.ValueKind == JsonValueKind.String
        && string.Equals(property.GetString()?.Trim(), value, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-]{0,252}$", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._\-@]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccountName();
}
