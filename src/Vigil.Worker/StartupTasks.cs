using Vigil.Agents;
using Vigil.Contracts.Persistence;
using Vigil.Infrastructure;

namespace Vigil.Worker;

/// <summary>
/// Registered before the Temporal worker, so it finishes before polling starts: checks that the database has every
/// migration of this build (Vigil.MigrationService applies them), then publishes the agent catalog for the Agent
/// Explorer (idempotent, so every replica can do it).
/// </summary>
internal sealed class StartupTasks(IServiceProvider services, bool persistent) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (persistent)
        {
            await services.EnsureVigilDatabaseMigratedAsync(cancellationToken);
        }

        var catalog = services.GetRequiredService<AgentCatalog>();
        await services.GetRequiredService<IAgentDefinitionStore>().PublishAsync(
            [.. catalog.Definitions.Select(definition => catalog.Spec(definition.Name))],
            services.GetRequiredService<TimeProvider>().GetUtcNow(),
            cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
