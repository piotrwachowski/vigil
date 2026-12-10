using Vigil.AppHost;

var builder = DistributedApplication.CreateBuilder(args);

// Full-Docker mode: `aspire deploy` generates Docker Compose files and runs every resource as a container.
// `aspire run` ignores this environment: infrastructure runs in containers, services run as processes.
// Vigil:Deploy:Replicas:worker / :api run several identical containers; checked here so a wrong value fails at once.
ComposeReplicas.Read(builder.Configuration);
builder.AddDockerComposeEnvironment("vigil")
    .ConfigureComposeFile(file =>
    {
        LoopbackPorts.Apply(file);
        ComposeStartupOrder.Apply(file);
        ComposeReplicas.Apply(file, builder.Configuration);
    })
    // The released dashboard image at the pinned Aspire version, not the default mutable nightly tag.
    .WithDashboard(dashboard => dashboard.WithImageRegistry("mcr.microsoft.com").WithImage("aspire/dashboard", "17.0.0"));

var postgres = builder.AddPostgres("postgres")
    .WithImage("pgvector/pgvector", "0.8.7-pg18");
var vigilDb = postgres.AddDatabase("vigildb");

// The API's own read-only login: the worker creates it after migrating (ApiDatabaseRole),
// and the API connects with it instead of the superuser, so it can read and LISTEN but never write.
var apiDbPassword = builder.AddParameter("api-db-password", new GenerateParameterDefault { MinLength = 24, Special = false }, secret: true, persist: true);
var postgresEndpoint = postgres.Resource.PrimaryEndpoint;
var apiConnectionString = ReferenceExpression.Create(
    $"Host={postgresEndpoint.Property(EndpointProperty.Host)};Port={postgresEndpoint.Property(EndpointProperty.Port)};Username=vigil_api;Password={apiDbPassword};Database={vigilDb.Resource.DatabaseName}");

if (builder.ExecutionContext.IsPublishMode)
{
    // `aspire run` creates the database through the orchestrator; the Compose deployment has no such step,
    // so the Postgres image creates it on first initialisation instead.
    postgres.WithEnvironment("POSTGRES_DB", vigilDb.Resource.DatabaseName);
}

var temporal = TemporalResources.Add(builder);

// Migrations: a one-shot job that migrates the database and creates the API's login, then exits. Workers and API
// replicas wait for it to complete and never migrate themselves.
var migrations = builder.AddDotnetProject("migrations", "../Vigil.MigrationService/Vigil.MigrationService.csproj")
    .WithReference(vigilDb)
    .WaitFor(vigilDb)
    .WithEnvironment("Vigil__Database__ApiPassword", apiDbPassword);

// Worker: hosts workflows, activities and agents. Prompts, tools and model credentials live only here.
var worker = builder.AddDotnetProject("worker", "../Vigil.Worker/Vigil.Worker.csproj")
    .WithTemporal(temporal)
    .WithReference(vigilDb)
    .WaitForCompletion(migrations);

// Optional pacing of the scripted models (ms per model call), so a browser can watch an investigation unfold and the UI
// end-to-end run can stop the worker mid-investigation (scripts/e2e-ui.ps1). Unset: full speed.
if (builder.Configuration["Vigil:Models:Scripted:DelayMs"] is { Length: > 0 } scriptedDelay)
{
    worker.WithEnvironment("Vigil__Models__Scripted__DelayMs", scriptedDelay);
}

// API: thin client (workflow types and task queues only).
var api = builder.AddDotnetProject("api", "../Vigil.Api/Vigil.Api.csproj")
    .WithTemporal(temporal)
    .WithEnvironment("ConnectionStrings__vigildb", apiConnectionString)
    .WaitForCompletion(migrations)
    // Development authentication (Vigil.Api/Auth): one fixed local identity that no request header can change; every
    // published port is on loopback (LoopbackPorts). It fails closed in any other mode.
    .WithEnvironment("Vigil__Auth__Mode", "Dev")
    // In `aspire run` the local developer is analyst and lead, so the Memory page can take items out of use.
    // A Docker deployment is analyst only: curating memory needs a real identity.
    .WithEnvironment("Vigil__Auth__DevRoles", builder.ExecutionContext.IsPublishMode ? "analyst" : "analyst,lead")
    .WithHttpHealthCheck("/health")
    .WithExternalHttpEndpoints();

// In the full-Docker mode the UI's build output is served by the API container.
var ui = builder.AddViteApp("ui", "../../web/vigil-ui")
    .WithReference(api)
    .WaitFor(api);

api.PublishWithContainerFiles(ui, "wwwroot");

builder.Build().Run();
