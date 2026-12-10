using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vigil.Api.Investigations;

namespace Vigil.Api.Tests;

/// <summary>
/// The API's entry points: browser security headers and host filtering; a request cannot choose its identity outside
/// the test host; actor names are bounded; settings stay within their
/// ranges and only development and tests may skip the review; malformed idempotency keys and memory queries are refused.
/// The API runs alone (no database, no Temporal): every check here answers before either is reached.
/// </summary>
public sealed class ApiSecurityTests
{
    private const string ExpectedPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; " +
        "connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_response_carries_the_browser_security_headers()
    {
        await using var host = new Host("Testing");
        using var client = host.CreateClient();

        foreach (var path in new[] { "/api/system/info", "/alive", "/" })
        {
            using var response = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            response.Headers.GetValues("Content-Security-Policy").Should().Equal([ExpectedPolicy], path);
            response.Headers.GetValues("X-Content-Type-Options").Should().Equal(["nosniff"], path);
            response.Headers.GetValues("Referrer-Policy").Should().Equal(["strict-origin-when-cross-origin"], path);
        }
    }

    [Fact]
    public async Task An_error_answered_by_the_exception_handler_keeps_the_browser_security_headers()
    {
        // The exception handler clears the response before writing its ProblemDetails.
        await using var host = new Host("Testing");
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Vigil-User", "alice@soc.example");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/investigations/inv-any/actions/action-1/decision")
        {
            Content = JsonContent.Create(new ActionDecisionRequest("approve", "Contain it.")),
        };
        request.Headers.TryAddWithoutValidation(InvestigationEndpoints.IdempotencyHeader, "not valid").Should().BeTrue();

        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a CommandRejectedException, answered by the exception handler");
        response.Headers.GetValues("Content-Security-Policy").Should().Equal(ExpectedPolicy);
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        response.Headers.GetValues("Referrer-Policy").Should().Equal("strict-origin-when-cross-origin");
    }

    [Fact]
    public async Task Without_a_user_only_the_public_endpoints_answer_and_an_endpoint_without_a_policy_is_denied()
    {
        // Deny by default. "None" authenticates nobody, so every request here is anonymous.
        await using var host = new Host("Testing", ("Vigil:Auth:Mode", "None"));
        using var client = host.CreateClient();

        foreach (var path in new[] { "/api/system/info", "/alive", "/openapi/v1.json" })
        {
            using var open = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            open.StatusCode.Should().Be(HttpStatusCode.OK, path);
        }

        using var health = await client.GetAsync(new Uri("/health", UriKind.Relative), Ct);
        health.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized, "a container health check has no user");
        foreach (var path in new[] { "/api/investigations", "/api/agents", "/api/memory", "/api/no-such-route" })
        {
            using var denied = await client.GetAsync(new Uri(path, UriKind.Relative), Ct);
            denied.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
        }

        // Every endpoint either names its policy or is one of the public ones; anything new falls to the fallback policy.
        var endpoints = host.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().ToList();
        endpoints.Where(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() is not null)
            .Select(e => e.RoutePattern.RawText).Should().BeEquivalentTo("/api/system/info", "/health", "/alive", "/openapi/{documentName}.json");
        var options = host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Authorization.AuthorizationOptions>>().Value;
        options.FallbackPolicy!.Requirements.Should().ContainSingle()
            .Which.Should().BeOfType<Microsoft.AspNetCore.Authorization.Infrastructure.DenyAnonymousAuthorizationRequirement>();
    }

    [Theory]
    [InlineData("attacker.example", HttpStatusCode.BadRequest)]
    [InlineData("vigil.attacker.example", HttpStatusCode.BadRequest)]
    [InlineData("localhost", HttpStatusCode.OK)]
    [InlineData("127.0.0.1", HttpStatusCode.OK)]
    [InlineData("[::1]", HttpStatusCode.OK)]
    public async Task Only_loopback_host_names_are_served(string hostName, HttpStatusCode expected)
    {
        await using var host = new Host("Testing");
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/system/info");
        request.Headers.Host = hostName;

        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(expected, "a DNS-rebound name must not reach the API");
    }

    [Fact]
    public async Task Outside_the_test_host_a_request_cannot_give_itself_a_role()
    {
        await using var host = new Host("Development", ("Vigil:Auth:Mode", "Dev"));
        using var client = host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/memory/status")
        {
            Content = JsonContent.Create(new { itemId = "x", status = "not_in_use", reason = "Spoofed lead." }),
        };
        request.Headers.Add("X-Vigil-User", "soc-lead@corp.example");
        request.Headers.Add("X-Vigil-Roles", "analyst,lead");

        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the configured identity is analyst only; the roles header is ignored");
    }

    [Fact]
    public async Task Outside_the_test_host_the_user_header_is_ignored_and_inside_it_an_invalid_name_is_refused()
    {
        var tooLong = new string('a', 257);
        await using var development = new Host("Development", ("Vigil:Auth:Mode", "Dev"));
        await using var testing = new Host("Testing");

        using var developmentClient = development.CreateClient();
        using var testingClient = testing.CreateClient();

        using var ignored = await CreateAsync(developmentClient, new { tokenBudget = 0 }, ("X-Vigil-User", tooLong));
        using var refused = await CreateAsync(testingClient, new { tokenBudget = 0 }, ("X-Vigil-User", tooLong));

        ignored.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the configured user is used, so the request reaches validation");
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "an actor has at most 256 characters");
    }

    [Fact]
    public async Task A_configured_user_that_is_not_a_valid_actor_stops_the_API_at_startup()
    {
        await using var host = new Host("Development", ("Vigil:Auth:Mode", "Dev"), ("Vigil:Auth:DevUser", new string('a', 300)));

        var start = () => host.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*Vigil:Auth:DevUser*");
    }

    [Fact]
    public async Task Settings_outside_their_ranges_are_validation_problems()
    {
        await using var host = new Host("Testing");
        using var client = host.CreateClient();

        using var response = await CreateAsync(client, new
        {
            tokenBudget = 10_000_000,
            modelCallBudget = 0,
            maxRounds = 21,
            managerIterationsPerRound = 51,
            maxReviewCycles = 6,
            humanSla = "00:00:05",
            informationTimeout = "8.00:00:00",
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Errors(response)).Should().BeEquivalentTo(
            "settings.tokenBudget", "settings.modelCallBudget", "settings.maxRounds", "settings.managerIterationsPerRound",
            "settings.maxReviewCycles", "settings.humanSla", "settings.informationTimeout");
    }

    [Fact]
    public async Task Only_development_and_test_deployments_may_skip_the_review()
    {
        await using var production = new Host("Production", ("Vigil:Auth:Mode", "Dev"));
        using var client = production.CreateClient();

        using var response = await CreateAsync(client, new { requireReview = false });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Errors(response)).Should().Equal("settings.requireReview");
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("semi;colon")]
    [InlineData("éclair")]
    public async Task A_malformed_idempotency_key_is_refused_before_anything_runs(string key)
    {
        await AssertRefusedKeyAsync(key);
    }

    [Fact]
    public async Task An_idempotency_key_longer_than_128_characters_is_refused()
    {
        await AssertRefusedKeyAsync(new string('k', InvestigationCommands.MaxIdempotencyKeyLength + 1));
    }

    [Fact]
    public async Task A_malformed_idempotency_key_on_a_memory_change_is_refused_before_anything_runs()
    {
        await using var host = new Host("Testing");
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Vigil-User", "lead@soc.example");
        client.DefaultRequestHeaders.Add("X-Vigil-Roles", "analyst,lead");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/memory/status")
        {
            Content = JsonContent.Create(new { itemId = "default/inv-1/decision-1/lesson", status = "not_in_use", reason = "Stale." }),
        };
        request.Headers.TryAddWithoutValidation(InvestigationEndpoints.IdempotencyHeader, new string('k', InvestigationCommands.MaxIdempotencyKeyLength + 1))
            .Should().BeTrue();

        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the same rule as the decision endpoints, checked before Temporal is reached");
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct)).GetProperty("title").GetString().Should().Be("Invalid Idempotency-Key");
    }

    [Theory]
    [InlineData("kind=memory")]
    [InlineData("limit=0")]
    [InlineData("limit=501")]
    public async Task A_memory_query_outside_its_bounds_is_refused(string query)
    {
        await using var host = new Host("Testing");
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Vigil-User", "alice@soc.example");
        client.DefaultRequestHeaders.Add("X-Vigil-Roles", "analyst");

        using var response = await client.GetAsync(new Uri($"/api/memory?{query}", UriKind.Relative), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_memory_scope_longer_than_200_characters_is_refused()
    {
        await using var host = new Host("Testing");
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Vigil-User", "alice@soc.example");

        using var response = await client.GetAsync(new Uri($"/api/memory?scope={new string('s', 201)}", UriKind.Relative), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    public static TheoryData<string, string, string, string?> ControlCharacters() => new()
    {
        { "/api/investigations/inv-any/actions/action-1/decision", """{"decision":"approve","reason":"Contain it.\u0000"}""", "Reason", null },
        { "/api/investigations/inv-any/questions/info-1/answer", """{"answer":"Yes.\u001b[2J"}""", "Answer", null },
        { "/api/investigations/inv-any/review", """{"verdict":"request_more","reason":"Not yet.","instructions":"Check \u0085 the DC."}""", "Instructions", null },
        { "/api/investigations/inv-any/review", """{"verdict":"reject","reason":"Wrong.","teach":true,"correctClassification":"false\u0000"}""", "CorrectClassification", null },
        { "/api/investigations", """{"scenario":"suspicious-laptop","alert":"EDR alert\u0000 on LAPTOP-7."}""", "Alert", null },
        { "/api/memory/status", """{"itemId":"default/inv-1/decision-1/lesson","status":"not_in_use","reason":"Stale.\u0007"}""", "Reason", "lead" },
    };

    [Theory]
    [MemberData(nameof(ControlCharacters))]
    public async Task A_persons_text_with_a_control_character_other_than_tab_or_line_break_is_refused(string path, string body, string field, string? role)
    {
        await using var host = new Host("Testing");
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Vigil-User", "alice@soc.example");
        client.DefaultRequestHeaders.Add("X-Vigil-Roles", role is null ? "analyst" : $"analyst,{role}");

        using var response = await client.PostAsync(new Uri(path, UriKind.Relative), new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Errors(response)).Should().Equal(field);
    }

    [Theory]
    [InlineData("Line one.\nLine two.\r\n\tIndented.", true)]
    [InlineData("Plain text, ünïcödé and emoji 🛡.", true)]
    [InlineData(null, true)]
    [InlineData("NUL\0", false)]
    [InlineData("Escape\u001b", false)]
    [InlineData("Delete\u007f", false)]
    [InlineData("Next line\u0085", false)]
    public void Tabs_and_line_breaks_are_a_persons_text_other_control_characters_are_not(string? text, bool valid) =>
        HumanTextAttribute.IsValid(text).Should().Be(valid);

    [Fact]
    public async Task Refused_requests_are_logged_with_who_what_and_the_status_but_not_the_persons_text()
    {
        await using var host = new Host("Testing");
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Vigil-User", "alice@soc.example");
        client.DefaultRequestHeaders.Add("X-Vigil-Roles", "viewer");

        // A command the role may not send (403), an invalid body (400), and a read that finds nothing (404, not logged).
        using var forbidden = await client.PostAsync(new Uri("/api/investigations/inv-any/actions/action-1/decision", UriKind.Relative),
            JsonContent.Create(new ActionDecisionRequest("approve", "secret reason")), Ct);
        client.DefaultRequestHeaders.Remove("X-Vigil-Roles");
        client.DefaultRequestHeaders.Add("X-Vigil-Roles", "analyst");
        using var invalid = await client.PostAsync(new Uri("/api/investigations/inv-any/actions/action-1/decision", UriKind.Relative),
            JsonContent.Create(new ActionDecisionRequest("maybe", "another secret")), Ct);
        using var missing = await client.GetAsync(new Uri("/api/no-such-route", UriKind.Relative), Ct);

        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var refused = host.Logs.Where(l => l.EventId == 4000).Select(l => l.Message).ToList();
        refused.Should().Equal(
            "Refused POST /api/investigations/inv-any/actions/action-1/decision with 403 for alice@soc.example (endpoint DecideAction).",
            "Refused POST /api/investigations/inv-any/actions/action-1/decision with 400 for alice@soc.example (endpoint DecideAction).");
        host.Logs.Should().NotContain(l => l.Message.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_line_break_in_a_refused_requests_path_cannot_forge_a_log_line()
    {
        await using var host = new Host("Testing");
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Vigil-User", "alice@soc.example");
        client.DefaultRequestHeaders.Add("X-Vigil-Roles", "viewer");

        using var response = await client.PostAsync(
            new Uri("/api/investigations/x%0D%0ARefused POST forged with 200/actions/a/decision", UriKind.Relative),
            JsonContent.Create(new ActionDecisionRequest("approve", "Contain it.")), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        host.Logs.Where(l => l.EventId == 4000).Select(l => l.Message).Should().ContainSingle().Which
            .Should().NotContainAny("\r", "\n").And.Contain("x\\u000d\\u000aRefused POST");
        Vigil.Api.RefusedRequestLogging.Escaped("tab\there").Should().Be("tab\\u0009here");
        Vigil.Api.RefusedRequestLogging.Escaped(null).Should().BeEmpty();
    }

    private sealed class CapturingLoggerProvider(System.Collections.Concurrent.ConcurrentQueue<(string, int, string)> logs) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, logs);

        public void Dispose()
        {
        }

        private sealed class Logger(string category, System.Collections.Concurrent.ConcurrentQueue<(string, int, string)> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                logs.Enqueue((category, eventId.Id, formatter(state, exception)));
        }
    }

    private static async Task AssertRefusedKeyAsync(string key)
    {
        await using var host = new Host("Testing");
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Vigil-User", "alice@soc.example");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/investigations/inv-any/actions/action-1/decision")
        {
            Content = JsonContent.Create(new ActionDecisionRequest("approve", "Contain it.")),
        };
        request.Headers.TryAddWithoutValidation(InvestigationEndpoints.IdempotencyHeader, key).Should().BeTrue();

        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct)).GetProperty("title").GetString().Should().Be("Invalid Idempotency-Key");
    }

    private static async Task<HttpResponseMessage> CreateAsync(HttpClient client, object settings, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/investigations")
        {
            Content = JsonContent.Create(new { scenario = "suspicious-laptop", alert = "EDR alert on LAPTOP-7.", settings }),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }

        return await client.SendAsync(request, Ct);
    }

    private static async Task<IReadOnlyList<string>> Errors(HttpResponseMessage response) =>
        [.. JsonElement.Parse(await response.Content.ReadAsStringAsync(Ct)).GetProperty("errors").EnumerateObject().Select(e => e.Name)];

    /// <summary>The API in <paramref name="environment"/>, with no reachable database or Temporal server.</summary>
    private sealed class Host(string environment, params (string Key, string Value)[] settings) : WebApplicationFactory<Program>
    {
        /// <summary>Every log entry the API wrote: category, event id and the formatted message.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<(string Category, int EventId, string Message)> Logs { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureLogging(logging => logging.AddProvider(new CapturingLoggerProvider(Logs)));
            builder.UseEnvironment(environment);
            builder.UseSetting("ConnectionStrings:vigildb", "Host=127.0.0.1;Port=1;Database=vigildb;Username=test;Password=test");
            builder.UseSetting("TEMPORAL_ADDRESS", "127.0.0.1:1");
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        }
    }
}
