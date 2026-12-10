using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Vigil.Api.Auth;

/// <summary>
/// Authentication placeholder until a real identity provider. In <c>Dev</c> mode (<c>Vigil:Auth:Mode</c>) every request
/// is one local identity: the configured user (<c>Vigil:Auth:DevUser</c>) with the configured roles (<c>Vigil:Auth:DevRoles</c>).
/// Only the test host (environment <c>Testing</c>) lets a request choose its identity with <c>X-Vigil-User</c> and
/// <c>X-Vigil-Roles</c>: anywhere else a client cannot set the actor of an approval or give itself a role.
/// In any other mode nobody is authenticated, so every protected endpoint answers 401: the
/// placeholder fails closed. Endpoints depend only on the policies in <see cref="VigilPolicies"/>, so a real scheme
/// replaces this without touching them.
/// </summary>
public sealed class DevAuthenticationHandler(IOptionsMonitor<DevAuthenticationOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<DevAuthenticationOptions>(options, logger, encoder)
{
    public const string SchemeName = "VigilDev";
    public const string UserHeader = "X-Vigil-User";
    public const string RolesHeader = "X-Vigil-Roles";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Options.Enabled)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var user = Options.TrustIdentityHeaders && Request.Headers[UserHeader].ToString() is { Length: > 0 } header ? header : Options.DefaultUser;
        if (!Actors.IsValid(user))
        {
            return Task.FromResult(AuthenticateResult.Fail($"The user name is not a valid actor ({Actors.Rule})."));
        }

        var roles = Options.TrustIdentityHeaders && Request.Headers[RolesHeader].ToString() is { Length: > 0 } list
            ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : Options.DefaultRoles;
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, user), .. roles.Select(role => new Claim(ClaimTypes.Role, role))], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}

public sealed class DevAuthenticationOptions : AuthenticationSchemeOptions
{
    public bool Enabled { get; set; }

    /// <summary>Lets <c>X-Vigil-User</c> and <c>X-Vigil-Roles</c> choose the identity: the test host only.</summary>
    public bool TrustIdentityHeaders { get; set; }

    public string DefaultUser { get; set; } = "dev-analyst@vigil.local";

    public IReadOnlyList<string> DefaultRoles { get; set; } = [VigilRoles.Analyst];
}

public static class VigilRoles
{
    /// <summary>Decides actions, answers questions, reviews reports, creates investigations.</summary>
    public const string Analyst = "analyst";

    /// <summary>Curates persistent memory: takes cases and lessons out of use or puts them back.</summary>
    public const string Lead = "lead";
}

/// <summary>The authorization hooks endpoints use.</summary>
public static class VigilPolicies
{
    /// <summary>Read investigations, events, context packets and the agent catalog.</summary>
    public const string Read = "vigil.read";

    /// <summary>Create investigations and make human decisions.</summary>
    public const string Decide = "vigil.decide";

    /// <summary>Take memory items out of use or put them back (role <see cref="VigilRoles.Lead"/>).</summary>
    public const string Curate = "vigil.curate";

    public static IServiceCollection AddVigilAuth(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var mode = configuration["Vigil:Auth:Mode"] ?? (environment.IsDevelopment() || environment.IsEnvironment("Testing") ? "Dev" : "None");
        var devUser = configuration["Vigil:Auth:DevUser"];
        if (devUser is not null && !Actors.IsValid(devUser))
        {
            // At startup, not on the first request: a bad identity must not reach the audit.
            throw new InvalidOperationException($"Vigil:Auth:DevUser is not a valid actor ({Actors.Rule}).");
        }

        services.AddAuthentication(DevAuthenticationHandler.SchemeName)
            .AddScheme<DevAuthenticationOptions, DevAuthenticationHandler>(DevAuthenticationHandler.SchemeName, options =>
            {
                options.Enabled = string.Equals(mode, "Dev", StringComparison.OrdinalIgnoreCase);
                options.TrustIdentityHeaders = environment.IsEnvironment("Testing");
                options.DefaultUser = devUser ?? options.DefaultUser;

                if (configuration["Vigil:Auth:DevRoles"] is { Length: > 0 } roles)
                {
                    options.DefaultRoles = roles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                }
            });
        // Deny by default: an endpoint added without
        // authorization metadata needs an authenticated user; public ones say AllowAnonymous.
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(Read, policy => policy.RequireAuthenticatedUser())
            .AddPolicy(Decide, policy => policy.RequireAuthenticatedUser().RequireRole(VigilRoles.Analyst))
            .AddPolicy(Curate, policy => policy.RequireAuthenticatedUser().RequireRole(VigilRoles.Lead));
        return services;
    }

    /// <summary>The actor recorded with a human decision: the authenticated user's name.</summary>
    public static string Actor(this ClaimsPrincipal user) =>
        user?.Identity?.Name is { Length: > 0 } name ? name : throw new InvalidOperationException("No authenticated user.");
}

/// <summary>
/// What may be recorded as the actor of a human decision: it lands in the audit, in events, in memory and in the manager's
/// prompt. The domain checks the same rule for decisions that reach a workflow another way.
/// </summary>
public static class Actors
{
    public const int MaxLength = 256;

    public const string Rule = "1 to 256 characters, no control characters";

    public static bool IsValid(string? actor) =>
        !string.IsNullOrWhiteSpace(actor) && actor.Trim().Length <= MaxLength && !actor.Any(char.IsControl);
}
