using System.Reflection;
using Vigil.Api;
using Vigil.Api.Auth;
using Vigil.Api.Investigations;
using Vigil.Api.Memory;
using Vigil.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.AddTemporalTracing();
builder.AddVigilPersistence();
builder.Services.AddVigilEventNotifications();

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<CommandRejectedHandler>();
builder.Services.AddValidation();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict;
    // Enums as their names on the HTTP API (the UI shows them); Temporal payloads keep their own converter.
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});
builder.Services.AddOpenApi(options => options.AddDocumentTransformer((document, _, _) =>
{
    // The contract (docs/api/openapi.json) must not depend on the host it was generated on.
    document.Servers?.Clear();
    document.Info.Title = "Vigil API";
    document.Info.Description = "Investigations, human decisions and the live event stream (Server-Sent Events). Generated; reviewed as docs/api/openapi.json.";
    return Task.CompletedTask;
}));
builder.Services.AddVigilAuth(builder.Configuration, builder.Environment);

// Lazily connected: the API starts (and reports healthy) before Temporal is reachable.
var temporalOptions = builder.Configuration.CreateTemporalConnectOptions();
builder.Services.AddTemporalClient(options =>
{
    options.TargetHost = temporalOptions.TargetHost;
    options.Namespace = temporalOptions.Namespace;
    options.Interceptors = temporalOptions.Interceptors;
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<InvestigationCommands>();
builder.Services.AddSingleton<MemoryCommands>();
builder.Services.AddSingleton<ReadModels>();
builder.Services.AddSingleton<EventFeed>();

var app = builder.Build();

// Browser security headers on every response. The API also serves the built UI, which loads only its own scripts, styles
// and fonts.
// Inline styles stay allowed because Base UI injects <style> elements; inline scripts do not. Host filtering is on through
// AllowedHosts (appsettings.json), so a DNS-rebound name is answered 400.
// Set in OnStarting, just before the headers go out: the exception handler clears the response before it writes its
// ProblemDetails, which would drop headers set earlier.
app.Use((context, next) =>
{
    context.Response.OnStarting(static state =>
    {
        var headers = ((HttpContext)state).Response.Headers;
        headers.ContentSecurityPolicy = SecurityHeaders.ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        return Task.CompletedTask;
    }, context);
    return next(context);
});
app.UseRefusedRequestLogging(); // outside the exception handler, so it sees the final status of every response
app.UseExceptionHandler();
app.UseStatusCodePages();

// In the full-Docker mode the built UI is copied into wwwroot (AppHost: PublishWithContainerFiles). Served before
// authentication: the bundle is public, and the fallback authorization policy would otherwise apply to every file.
app.UseFileServer();
app.UseAuthentication();
app.UseAuthorization();

if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
{
    app.MapOpenApi().AllowAnonymous();
}

var api = app.MapGroup("/api");

api.MapGet("/system/info", () => TypedResults.Ok(new SystemInfo(
        "Vigil.Api",
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown")))
    .WithName("GetSystemInfo")
    .WithTags("System")
    .AllowAnonymous();

app.MapVigilApi();
app.MapVigilMemory();
app.MapDefaultEndpoints();

app.Run();

internal sealed record SystemInfo(string Service, string Version);

internal static class SecurityHeaders
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; " +
        "connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
}
