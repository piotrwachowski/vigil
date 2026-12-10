using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Vigil.Worker.Models;

/// <summary>The cost of one model call, computed when the call is recorded and frozen in its event.</summary>
/// <param name="Amount">The amount in <paramref name="Currency"/>.</param>
/// <param name="Currency">ISO 4217 code.</param>
/// <param name="Source"><c>local</c>: computed by Vigil from its price table.</param>
/// <param name="PriceVersion">The price table version the amount was computed with.</param>
public sealed record ModelCost(decimal Amount, string Currency, string Source, string PriceVersion);

/// <summary>One priced model: a regular expression on the served model id and prices per million tokens.</summary>
public sealed record ModelPrice(string Match, decimal InputPerMillion, decimal CachedInputPerMillion, decimal OutputPerMillion);

/// <summary>
/// A versioned price table (<c>Vigil:Models:Pricing</c>), applied to the served model when a call is recorded:
/// <c>(input - cached) × input price + cached × cached price + output × output price</c>. Token counts follow MEAI and
/// the OTel GenAI conventions: cached tokens are part of the input and reasoning tokens part of the output (billed as
/// output). A model the table does not know, or a call without usage, gets no cost (unpriced), never zero.
/// </summary>
public sealed class ModelPricing
{
    public const string Section = "Vigil:Models:Pricing";
    public const string LocalSource = "local";

    private readonly IReadOnlyList<(Regex Match, ModelPrice Price)> _models;

    public ModelPricing(string version, string currency, IReadOnlyList<ModelPrice> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        if (models.Count > 0 && (string.IsNullOrWhiteSpace(version) || currency is not { Length: 3 }))
        {
            throw new InvalidOperationException($"{Section}: Version and a 3-letter Currency are required when models are priced.");
        }

        foreach (var model in models)
        {
            if (model.InputPerMillion < 0 || model.CachedInputPerMillion < 0 || model.OutputPerMillion < 0)
            {
                throw new InvalidOperationException($"{Section}: prices of '{model.Match}' must not be negative.");
            }
        }

        Version = version;
        Currency = currency;
        _models = [.. models.Select(m => (new Regex(m.Match, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)), m))];
    }

    public static ModelPricing None { get; } = new(string.Empty, string.Empty, []);

    public string Version { get; }

    public string Currency { get; }

    public static ModelPricing FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(Section);
        var models = section.GetSection("Models").GetChildren().Select(model => new ModelPrice(
            model["Match"] ?? throw new InvalidOperationException($"{model.Path}: Match is required."),
            Price(model, "InputPerMillion"),
            Price(model, "CachedInputPerMillion"),
            Price(model, "OutputPerMillion"))).ToList();
        return models.Count == 0 ? None : new ModelPricing(section["Version"] ?? string.Empty, section["Currency"] ?? string.Empty, models);
    }

    /// <summary>The cost of a call, or null when the model is not priced or the usage is incomplete.</summary>
    public ModelCost? Price(string? servedModel, UsageDetails? usage)
    {
        if (servedModel is null || usage?.InputTokenCount is not { } input || usage.OutputTokenCount is not { } output
            || _models.FirstOrDefault(m => m.Match.IsMatch(servedModel)).Price is not { } price)
        {
            return null;
        }

        var cached = Math.Clamp(usage.CachedInputTokenCount ?? 0, 0, input);
        var amount = (((input - cached) * price.InputPerMillion) + (cached * price.CachedInputPerMillion) + (output * price.OutputPerMillion)) / 1_000_000m;
        return new ModelCost(amount, Currency, LocalSource, Version);
    }

    private static decimal Price(IConfigurationSection model, string key) =>
        decimal.TryParse(model[key], NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException($"{model.Path}:{key} must be a number.");
}

/// <summary>Log messages of the price table.</summary>
public static partial class ModelPricingLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "No model prices are configured ({Section}; content root {ContentRoot}): live model calls will be recorded unpriced.")]
    public static partial void NoPrices(ILogger logger, string section, string contentRoot);
}
