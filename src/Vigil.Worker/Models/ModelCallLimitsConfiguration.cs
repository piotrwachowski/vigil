using System.Globalization;
using Vigil.Orchestration;

namespace Vigil.Worker.Models;

/// <summary>
/// Reads <see cref="ModelCallLimits"/> from <c>Vigil:Models:RateLimit:{CallsPerSecond,MaxConcurrentCalls}</c>. Unset values
/// mean no limit. Size them from the provider's quota.
/// </summary>
public static class ModelCallLimitsConfiguration
{
    public const string Section = "Vigil:Models:RateLimit";

    public static ModelCallLimits FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(Section);
        var perSecond = Parse(section["CallsPerSecond"], double.Parse);
        var concurrent = Parse(section["MaxConcurrentCalls"], int.Parse);
        if (perSecond is <= 0)
        {
            throw new InvalidOperationException($"{Section}:CallsPerSecond must be positive (got {perSecond}).");
        }

        if (concurrent is <= 0)
        {
            throw new InvalidOperationException($"{Section}:MaxConcurrentCalls must be positive (got {concurrent}).");
        }

        return new ModelCallLimits(perSecond, concurrent);
    }

    private static T? Parse<T>(string? value, Func<string, IFormatProvider, T> parse)
        where T : struct =>
        string.IsNullOrWhiteSpace(value) ? null : parse(value, CultureInfo.InvariantCulture);
}
