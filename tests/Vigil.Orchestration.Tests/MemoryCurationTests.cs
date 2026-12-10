using System.Text.Json;
using Temporalio.Client;
using Temporalio.Exceptions;
using Vigil.Contracts;
using Vigil.Contracts.Events;
using Vigil.Contracts.Memory;
using Vigil.Orchestration.Tests.Support;
using Vigil.Orchestration.Workflows;
using Vigil.Simulation.Models;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// A lead takes a memory item out of use or puts it back: the <see cref="MemoryCurationWorkflow"/> runs the
/// change on the worker, the store records who, why and when, and the investigation the item came from logs
/// <c>MEMORY_STATUS_CHANGED</c>. A refusal reaches the caller with its reason and an error type the API maps (404, 409).
/// Records the workflow's golden history.
/// </summary>
public sealed class MemoryCurationTests(TemporalServerFixture server)
{
    public const string GoldenId = "golden-memory-curation";

    [Fact]
    public async Task A_lead_takes_a_lesson_out_of_use_and_the_change_is_recorded_and_logged()
    {
        var harness = new VigilWorkerHarness(server, new ScriptedModels());
        IMemoryStore memory = harness.Stores;
        var lesson = MemoryStoreContract.Lesson("lesson-curated", MemoryScopes.Default, "false_positive", "ws-admin-3");
        await memory.RecordAsync(lesson, HashingEmbeddingGenerator.Embed(lesson.Write.Text, 1024), Ct);
        var change = new MemoryStatusChange(lesson.Write.Id, MemoryScopes.Default, MemoryStatuses.NotInUse, "lead@soc.example", "Superseded by the new SCCM policy.");
        var id = Recording ? GoldenId : $"memory-status-{Guid.NewGuid():N}";

        await harness.RunAsync(async () =>
        {
            var receipt = await harness.Client.ExecuteWorkflowAsync(
                (MemoryCurationWorkflow wf) => wf.RunAsync(change), new WorkflowOptions(id, harness.TaskQueue));
            receipt.Should().Be(new MemoryStatusReceipt(lesson.Write.Id, MemoryKinds.Lesson, "inv-lesson-curated", MemoryStatuses.InUse, MemoryStatuses.NotInUse));

            var unknown = change with { ItemId = "lesson-missing" };
            var failure = await FluentActions.Awaiting(() => harness.Client.ExecuteWorkflowAsync(
                    (MemoryCurationWorkflow wf) => wf.RunAsync(unknown), new WorkflowOptions($"memory-status-{Guid.NewGuid():N}", harness.TaskQueue)))
                .Should().ThrowAsync<WorkflowFailedException>();
            failure.Which.InnerException!.InnerException.Should().BeOfType<ApplicationFailureException>()
                .Which.ErrorType.Should().Be(WorkflowNames.UnknownMemoryItem);

            if (Recording)
            {
                await GoldenHistories.SaveAsync(await harness.Client.GetWorkflowHandle(id).FetchHistoryAsync());
            }
        });

        var stored = (await memory.ListAsync(MemoryScopes.Default, cancellationToken: Ct)).Single();
        stored.Status.Should().Be(MemoryStatuses.NotInUse);
        (stored.LastChange!.Actor, stored.LastChange.Reason).Should().Be(("lead@soc.example", "Superseded by the new SCCM policy."));

        var logged = (await harness.Stores.ReadAsync("inv-lesson-curated", cancellationToken: Ct)).Should().ContainSingle().Subject.Event;
        (logged.Type, logged.Actor, logged.WorkflowId).Should().Be((EventTypes.MemoryStatusChanged, "lead@soc.example", id));
        var payload = JsonElement.Parse(logged.Payload);
        (payload.GetProperty("previous").GetString(), payload.GetProperty("status").GetString(), payload.GetProperty("reason").GetString())
            .Should().Be((MemoryStatuses.InUse, MemoryStatuses.NotInUse, "Superseded by the new SCCM policy."));
    }

    [Fact]
    public async Task The_store_meets_the_status_contract() =>
        await MemoryStoreContract.StatusChangesAsync(new Infrastructure.Persistence.InMemoryStores(), Ct);

    private static bool Recording => GoldenHistories.Recording;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}
