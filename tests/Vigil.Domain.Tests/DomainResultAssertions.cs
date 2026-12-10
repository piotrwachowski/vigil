namespace Vigil.Domain.Tests;

/// <summary>
/// A C# 15 union value is a wrapper, not the case object: <c>Should().BeOfType&lt;Rejected&gt;()</c> sees
/// <see cref="DomainResult"/>. Match through the union with C# patterns instead.
/// </summary>
internal static class DomainResultAssertions
{
    /// <summary>Asserts the command was rejected and returns the reason.</summary>
    public static string ShouldBeRejected(this DomainResult result)
    {
        if (result is Rejected rejected)
        {
            return rejected.Reason;
        }

        result.IsAccepted().Should().BeFalse($"the command should have been rejected, but: {result.Describe()}");
        return string.Empty;
    }
}
