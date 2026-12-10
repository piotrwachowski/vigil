using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigil.Agents;
using Vigil.Api.Investigations;
using Vigil.Api.Tests.Support;
using Vigil.Contracts.Agents;
using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Events;
using Vigil.Contracts.Persistence;
using Vigil.Contracts.Projections;
using Vigil.Simulation.Scenarios;

namespace Vigil.Api.Tests;

/// <summary>
/// The API end to end (WebApplicationFactory, Testcontainers PostgreSQL, a local Temporal dev server and an in-process
/// scripted worker): create, then status, then the human decisions and the review, then closed; idempotent
/// creation; validation, authorization and refused decisions as ProblemDetails; the live read model equals the one
/// rebuilt from the full log.
/// </summary>
public sealed class InvestigationApiTests(ApiWorld world)
{
    private const string Alice = "alice@soc.example";

    [Fact]
    public async Task Create_then_status_then_decisions_and_review_then_closed()
    {
        var api = new ApiClient(world.Api.ClientFor(Alice));
        var id = NewId();
        var request = new CreateInvestigationRequest(SuspiciousLaptopScenario.Name, SuspiciousLaptopScenario.Alert, id);

        var ticket = await api.CreateAsync(request);
        ticket.Should().Be(new InvestigationTicket(id, "Open"));
        (await api.CreateAsync(request)).Should().Be(ticket, "creating with the same id returns the same investigation");

        var started = await api.WaitAsync(id, p => p.StartedAt is not null);
        started.Scenario.Should().Be(SuspiciousLaptopScenario.Name);
        (await api.ListAsync()).Should().Contain(s => s.Id == id);

        var awaiting = await api.WaitAsync(id, p => p.Pending.Count(t => t.Kind == "approval") == 3);
        awaiting.Status.Should().Be(InvestigationStatuses.AwaitingApproval);
        var key = Guid.NewGuid().ToString();
        var expected = new DecisionReceipt("decision-1", "action-1", "isolate_host LAPTOP-7: Approved");
        foreach (var attempt in new[] { "first", "retry" })
        {
            using var receipt = await api.DecideAsync(id, "action-1", ActionDecisions.Approve, "Contain the beaconing host.", key);
            receipt.StatusCode.Should().Be(HttpStatusCode.OK, attempt);
            (await receipt.Content.ReadFromJsonAsync<DecisionReceipt>(ApiClient.Json, TestContext.Current.CancellationToken))!
                .Should().Be(expected, $"the {attempt} gets the receipt of the one decision");
        }

        // The same key with another decision is 422, and that decision is not applied.
        await Problem(await api.DecideAsync(id, "action-2", ActionDecisions.Approve, "Disable the account.", key),
            HttpStatusCode.UnprocessableEntity, "already used for a different decision");
        await Problem(await api.DecideAsync(id, "action-1", ActionDecisions.Approve, "Another reason.", key),
            HttpStatusCode.UnprocessableEntity, "already used for a different decision");
        (await api.GetAsync(id))!.Pending.Should().Contain(t => t.Id == "action-2", "the refused request changed nothing");

        await Problem(await api.DecideAsync(id, "action-1", ActionDecisions.Reject, "Again."), HttpStatusCode.Conflict, "already decided");
        await Problem(await api.DecideAsync(id, "action-9", ActionDecisions.Approve, "Unknown."), HttpStatusCode.Conflict, "Unknown action");
        (await api.DecideAsync(id, "action-2", ActionDecisions.Reject, "Reset the password instead.")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await api.DecideAsync(id, "action-3", ActionDecisions.Approve, "Block the C2 address.")).StatusCode.Should().Be(HttpStatusCode.OK);

        var review = await api.WaitAsync(id, p => p.Status == InvestigationStatuses.AwaitingReview);
        review.Report!.Classification.Should().Be("true_positive");
        (await api.ReviewAsync(id, ReviewVerdicts.Accept, "Grounded and complete.")).StatusCode.Should().Be(HttpStatusCode.OK);

        var closed = await api.WaitAsync(id, p => p.Status == InvestigationStatuses.Closed);
        closed.Disposition.Should().Be("Accepted");
        closed.Pending.Should().BeEmpty();
        closed.Actions.Select(a => (a.Id, a.Status)).Should().Equal(("action-1", "executed"), ("action-2", "rejected"), ("action-3", "executed"));
        closed.Decisions.Should().HaveCount(4).And.OnlyContain(d => d.Actor == Alice, "the actor is the authenticated user");
        closed.Graph.Nodes.Should().Contain(n => n.Kind == "manager" && n.State == "completed")
            .And.Contain(n => n.Kind == "specialist" && n.Agent == "forensics")
            .And.Contain(n => n.Kind == "subagent");
        closed.Counters.ModelCalls.Should().BePositive();

        // A closed investigation takes no more decisions.
        await Problem(await api.ReviewAsync(id, ReviewVerdicts.Reject, "Too late."), HttpStatusCode.Conflict, "closed");

        // The live read model (folded incrementally while this test polled) equals the one rebuilt from the full log.
        var rebuilt = InvestigationProjector.Fold(id, await world.Events.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken));
        Serialize((await api.GetAsync(id))!).Should().Be(Serialize(rebuilt));

        // Findings and evidence for the workspace; every cited evidence id exists and is intact.
        var findings = (await api.Http.GetFromJsonAsync<List<FindingsRecord>>($"/api/investigations/{id}/findings", ApiClient.Json, TestContext.Current.CancellationToken))!;
        var evidence = (await api.Http.GetFromJsonAsync<List<EvidenceRecord>>($"/api/investigations/{id}/evidence", ApiClient.Json, TestContext.Current.CancellationToken))!;
        findings.Should().Contain(f => f.Agent == "forensics").And.OnlyContain(f => f.ArtifactId.StartsWith(id + "/", StringComparison.Ordinal));
        evidence.Should().NotBeEmpty().And.OnlyContain(e => e.Intact && !e.EvidenceId.Contains('/', StringComparison.Ordinal));
        findings.SelectMany(f => f.Observations.SelectMany(o => o.EvidenceRefs).Concat(f.Inferences.SelectMany(i => i.EvidenceRefs)))
            .Should().NotBeEmpty().And.BeSubsetOf(evidence.Select(e => e.EvidenceId));
        using var unknown = await api.Http.GetAsync(new Uri("/api/investigations/no-such-investigation/findings", UriKind.Relative), TestContext.Current.CancellationToken);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Tamper-evidence: every packet the Context Inspector shows hashes to the SHA-256 stored with it and
        // recorded in its CONTEXT_TRANSFERRED event.
        var transfers = (await world.Events.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken))
            .Where(e => e.Event.Type == EventTypes.ContextTransferred)
            .Select(e => JsonElement.Parse(e.Event.Payload))
            .ToList();
        transfers.Should().HaveCountGreaterThan(5);
        foreach (var transfer in transfers)
        {
            var packetId = transfer.GetProperty("packetId").GetString()!;
            var response = (await api.Http.GetFromJsonAsync<ContextPacketResponse>(
                $"/api/investigations/{id}/context/{packetId}", ApiClient.Json, TestContext.Current.CancellationToken))!;
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(response.Packet.Text)));
            hash.Should().Be(response.Packet.Sha256, $"packet {packetId} is unchanged since it was stored");
            hash.Should().Be(transfer.GetProperty("sha256").GetString(), $"packet {packetId} is the one the event log recorded");
        }
    }

    [Fact]
    public async Task The_agent_catalog_is_listed_without_the_system_prompts()
    {
        var catalog = AgentCatalog.CreateDefault();
        await world.Api.Services.GetRequiredService<IAgentDefinitionStore>().PublishAsync(
            [.. catalog.Definitions.Select(d => catalog.Spec(d.Name))], DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        var api = new ApiClient(world.Api.ClientFor());

        var agents = JsonElement.Parse(await api.Http.GetStringAsync(new Uri("/api/agents", UriKind.Relative), TestContext.Current.CancellationToken));

        var listed = agents.EnumerateArray().ToList();
        listed.Should().NotBeEmpty();
        foreach (var agent in listed)
        {
            agent.TryGetProperty("instructions", out var _).Should().BeFalse("prompts stay on the worker (security review finding 6)");
            agent.GetProperty("instructionsVersion").GetString().Should().NotBeNullOrEmpty("the version still identifies the prompt");
        }
    }

    [Fact]
    public async Task Invalid_requests_are_validation_problems_and_unknown_investigations_404()
    {
        var api = new ApiClient(world.Api.ClientFor());

        using var invalid = await api.Http.PostAsJsonAsync("/api/investigations",
            new { scenario = "Bad Scenario!", alert = "", id = "x" }, ApiClient.Json, TestContext.Current.CancellationToken);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = JsonElement.Parse(await invalid.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        problem.GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().Contain(["Scenario", "Alert", "Id"]);

        (await api.DecideAsync("inv-does-not-exist", "action-1", "maybe", "x")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await Problem(await api.DecideAsync("inv-does-not-exist", "action-1", ActionDecisions.Approve, "x"), HttpStatusCode.NotFound, "does not exist");
        (await api.GetAsync("inv-does-not-exist")).Should().BeNull();
        using var stream = await api.Http.GetAsync(new Uri("/api/investigations/inv-does-not-exist/events", UriKind.Relative), TestContext.Current.CancellationToken);
        stream.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Commands_need_the_analyst_role_and_reads_an_authenticated_user()
    {
        var viewer = new ApiClient(world.Api.ClientFor("viewer@soc.example", "viewer"));
        (await viewer.ListAsync()).Should().NotBeNull();
        using var create = await viewer.Http.PostAsJsonAsync("/api/investigations",
            new CreateInvestigationRequest(SuspiciousLaptopScenario.Name, "alert", NewId()), ApiClient.Json, TestContext.Current.CancellationToken);
        create.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.DecideAsync("any", "action-1", ActionDecisions.Approve, "x")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        await using var noAuthHost = new ApiHostWithoutAuth(world);
        using var anonymous = noAuthHost.CreateClient();
        (await anonymous.GetAsync(new Uri("/api/investigations", UriKind.Relative), TestContext.Current.CancellationToken))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized, "outside Dev mode the placeholder authenticates nobody");
    }

    [Fact]
    public async Task Request_more_reopens_and_the_second_report_is_accepted()
    {
        var api = new ApiClient(world.Api.ClientFor(Alice));
        var id = NewId();
        await api.CreateAsync(new CreateInvestigationRequest(BenignAdminScriptScenario.Name, BenignAdminScriptScenario.Alert, id));
        var analyst = new ApiAnalyst(api)
        {
            Review = task => task.Id == "report-1" ? (ReviewVerdicts.RequestMore, "Confirm the maintenance window with IT.") : (ReviewVerdicts.Accept, null),
        };

        var closed = await analyst.AttendAsync(id);

        closed.Disposition.Should().Be("Accepted");
        closed.PreviousReports.Should().ContainSingle().Which.Subject.Should().Be("report-1");
        closed.Report!.Subject.Should().Be("report-2");
        closed.Report.Classification.Should().Be("false_positive");
        closed.Decisions.Select(d => d.Decision).Should().Equal("request_more", "accept");
        closed.Timeline.Should().Contain(t => t.Type == "INVESTIGATION_REOPENED");
    }

    [Fact]
    public async Task An_id_the_registry_holds_but_Temporal_no_longer_knows_cannot_be_reused()
    {
        // Temporal forgets a closed workflow after its retention (a dev server, on restart); the
        // registry does not, and a second run must not add its events to the old record.
        var api = new ApiClient(world.Api.ClientFor(Alice));
        var id = NewId();
        var earlier = new InvestigationRecord(id, SuspiciousLaptopScenario.Name, "An earlier alert.", DateTimeOffset.UtcNow.AddDays(-40));
        (await world.Investigations.RegisterAsync(earlier, TestContext.Current.CancellationToken)).Should().BeTrue();

        using var response = await api.Http.PostAsJsonAsync("/api/investigations",
            new CreateInvestigationRequest(SuspiciousLaptopScenario.Name, SuspiciousLaptopScenario.Alert, id), ApiClient.Json, TestContext.Current.CancellationToken);

        await Problem(response, HttpStatusCode.Conflict, "already ran");
        (await world.Events.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken)).Should().BeEmpty();
        var describe = () => world.Temporal.Client.GetWorkflowHandle(id).DescribeAsync();
        await describe.Should().ThrowAsync<Temporalio.Exceptions.RpcException>("no workflow was started");
    }

    [Fact]
    public async Task An_id_taken_between_the_check_and_the_start_is_still_a_409()
    {
        // The race the pre-check cannot see: the registry does not have the id when the API looks, and does when the
        // new workflow registers. The workflow refuses it (InvestigationExists); the API must say 409, not 500.
        var id = NewId();
        var earlier = new InvestigationRecord(id, SuspiciousLaptopScenario.Name, "An earlier alert.", DateTimeOffset.UtcNow.AddDays(-40));
        (await world.Investigations.RegisterAsync(earlier, TestContext.Current.CancellationToken)).Should().BeTrue();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Vigil:TaskQueue"] = world.TaskQueue }).Build();
        var commands = new InvestigationCommands(world.Temporal.Client, new NothingRegistered(), world.Events, configuration, TimeProvider.System);

        var create = () => commands.CreateAsync(new CreateInvestigationRequest(SuspiciousLaptopScenario.Name, SuspiciousLaptopScenario.Alert, id),
            TestContext.Current.CancellationToken);

        var refused = (await create.Should().ThrowAsync<CommandRejectedException>()).Which;
        refused.Status.Should().Be(StatusCodes.Status409Conflict);
        refused.Message.Should().Contain("already ran");
        (await world.Events.ReadAsync(id, cancellationToken: TestContext.Current.CancellationToken)).Should().BeEmpty();
    }

    /// <summary>A registry that has nothing yet: what the API's pre-check saw just before another start took the id.</summary>
    private sealed class NothingRegistered : IInvestigationStore
    {
        public Task<bool> RegisterAsync(InvestigationRecord investigation, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<InvestigationRecord?> GetAsync(string investigationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<InvestigationRecord?>(null);
    }

    private static string NewId() => $"inv-api-{Guid.NewGuid():N}"[..24];

    private static string Serialize(InvestigationProjection projection) => JsonSerializer.Serialize(projection, ApiClient.Json);

    private static async Task Problem(HttpResponseMessage response, HttpStatusCode status, string detail)
    {
        using (response)
        {
            response.StatusCode.Should().Be(status);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
            var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            body.GetProperty("detail").GetString().Should().Contain(detail);
        }
    }

    /// <summary>The same API outside Dev mode (no authentication configured).</summary>
    private sealed class ApiHostWithoutAuth(ApiWorld world) : Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:vigildb", world.ConnectionString);
            builder.UseSetting("TEMPORAL_ADDRESS", "127.0.0.1:1");
            builder.UseSetting("Vigil:Auth:Mode", "None");
        }
    }
}
