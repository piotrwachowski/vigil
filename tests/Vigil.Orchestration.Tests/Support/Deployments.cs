using Temporalio.Api.Enums.V1;
using Temporalio.Api.WorkflowService.V1;
using Temporalio.Client;
using Temporalio.Exceptions;

namespace Vigil.Orchestration.Tests.Support;

/// <summary>
/// Makes a Worker Deployment Version current: wait until the server lists the version (it appears once its workers
/// poll), set it current with the deployment's conflict token, then wait until the routing change has propagated to the
/// task queues (the server propagates it asynchronously). Operators do the same with
/// <c>temporal worker deployment set-current-version</c> (<c>scripts/worker-version.ps1</c>).
/// </summary>
public static class Deployments
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);

    public static async Task SetCurrentAsync(ITemporalClient client, string deployment, string buildId, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var limit = timeout ?? TimeSpan.FromSeconds(60);
        cancellation.CancelAfter(limit);
        var token = cancellation.Token;
        var service = client.WorkflowService;
        var ns = client.Options.Namespace;
        var phase = "waiting for the server to list the version";
        string? lastRefusal = null;
        DescribeWorkerDeploymentResponse? last = null;

        try
        {
            while (true)
            {
                var described = last = await DescribeAsync(client, deployment, token);
                if (described?.WorkerDeploymentInfo.VersionSummaries.Any(v => v.DeploymentVersion?.BuildId == buildId) == true)
                {
                    phase = "setting the version current";
                    try
                    {
                        await service.SetWorkerDeploymentCurrentVersionAsync(new SetWorkerDeploymentCurrentVersionRequest
                        {
                            Namespace = ns,
                            DeploymentName = deployment,
                            BuildId = buildId,
                            ConflictToken = described.ConflictToken,
                            Identity = "vigil-tests",
                        });
                        break;
                    }
                    catch (RpcException e) when (e.Code is RpcException.StatusCode.FailedPrecondition or RpcException.StatusCode.Aborted)
                    {
                        // The version does not poll every queue of the current version yet, or the token went stale.
                        lastRefusal = $"{e.Code}: {e.Message}";
                    }
                }

                await Task.Delay(Poll, token);
            }

            phase = "waiting for the routing change to propagate";
            while ((last = await DescribeAsync(client, deployment, token))?.WorkerDeploymentInfo.RoutingConfigUpdateState
                == RoutingConfigUpdateState.InProgress)
            {
                await Task.Delay(Poll, token);
            }
        }
        catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            // Say why, instead of a bare cancellation: the phase, the server's last refusal and what it lists.
            var versions = last is null
                ? "deployment not found"
                : string.Join("; ", last.WorkerDeploymentInfo.VersionSummaries.Select(v =>
                    $"{v.DeploymentVersion?.BuildId} {v.Status} drainage {v.DrainageStatus}"));
            throw new TimeoutException(
                $"Version {buildId} of {deployment} was not current after {limit.TotalSeconds:0} s ({phase}). Last refusal: " +
                $"{lastRefusal ?? "none"}. Versions: {versions}. Routing: {last?.WorkerDeploymentInfo.RoutingConfigUpdateState}.");
        }
    }

    private static async Task<DescribeWorkerDeploymentResponse?> DescribeAsync(
        ITemporalClient client, string deployment, CancellationToken cancellationToken)
    {
        try
        {
            return await client.WorkflowService.DescribeWorkerDeploymentAsync(
                new DescribeWorkerDeploymentRequest { Namespace = client.Options.Namespace, DeploymentName = deployment },
                new RpcOptions { CancellationToken = cancellationToken });
        }
        catch (RpcException e) when (e.Code == RpcException.StatusCode.NotFound)
        {
            return null;
        }
    }
}
