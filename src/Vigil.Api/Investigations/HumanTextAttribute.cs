using System.ComponentModel.DataAnnotations;

namespace Vigil.Api.Investigations;

/// <summary>
/// Text a person sends (a reason, an answer, instructions, an alert) may hold tabs and line breaks but no other control
/// characters (the ones XML 1.0 allows); PostgreSQL cannot store a NUL in <c>text</c> or <c>jsonb</c>, so a decision
/// holding one would lose its <c>HUMAN_DECISION</c> event. The domain checks the same rule for decisions that reach a
/// workflow another way.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class HumanTextAttribute : ValidationAttribute
{
    public const string Rule = "May hold tabs and line breaks but no other control characters.";

    public HumanTextAttribute()
        : base(Rule)
    {
    }

    public static bool IsValid(string? text) =>
        text is null || !text.Any(c => char.IsControl(c) && c is not ('\t' or '\n' or '\r'));

    public override bool IsValid(object? value) => value is not string text || IsValid(text);
}
