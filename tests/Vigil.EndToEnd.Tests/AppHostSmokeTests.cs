using System.Net;
using Aspire.Hosting.Testing;
using Temporalio.Api.Enums.V1;
using Temporalio.Api.WorkflowService.V1;
using Temporalio.Client;
using Vigil.Contracts;
using TaskQueue = Temporalio.Api.TaskQueue.V1.TaskQueue;

[assembly: AssemblyFixture(typeof(Vigil.EndToEnd.Tests.AppHostFixture))]

namespace Vigil.EndToEnd.Tests;

/// <summary>The whole system starts with one command and every resource is usable.</summary>
public sealed class AppHostSmokeTests(AppHostFixture fixture)
{
    [Fact]
    public async Task All_resources_become_healthy()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(AppHostFixture.StartupTimeout);

        foreach (var resource in AppHostFixture.ResourceNames)
        {
            await fixture.App.ResourceNotifications.WaitForResourceHealthyAsync(resource, timeout.Token);
        }
    }

    [Fact]
    public async Task Api_health_endpoint_returns_200()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(AppHostFixture.StartupTimeout);
        await fixture.App.ResourceNotifications.WaitForResourceHealthyAsync("api", timeout.Token);

        using var client = fixture.App.CreateHttpClient("api");
        using var response = await client.GetAsync(new Uri("/health", UriKind.Relative), timeout.Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Worker_polls_the_investigations_task_queue()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(AppHostFixture.StartupTimeout);
        await fixture.App.ResourceNotifications.WaitForResourceHealthyAsync("temporal", timeout.Token);
        await fixture.App.ResourceNotifications.WaitForResourceHealthyAsync("worker", timeout.Token);

        var client = await TemporalClient.ConnectAsync(new TemporalClientConnectOptions(fixture.TemporalAddress()));
        var request = new DescribeTaskQueueRequest
        {
            Namespace = client.Options.Namespace,
            TaskQueue = new TaskQueue { Name = TaskQueues.Investigations },
            // The activity side of the queue: a worker always registers activities on it.
            TaskQueueType = TaskQueueType.Activity,
        };

        DescribeTaskQueueResponse? response = null;
        while (!timeout.IsCancellationRequested)
        {
            response = await client.WorkflowService.DescribeTaskQueueAsync(request, new() { CancellationToken = timeout.Token });
            if (response.Pollers.Count > 0)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), timeout.Token);
        }

        response.Should().NotBeNull();
        response!.Pollers.Should().NotBeEmpty("the worker must be polling {0}", TaskQueues.Investigations);
    }
}
