using System.Diagnostics;
using System.Net;

namespace Vigil.Api.Tests;

public sealed class SystemEndpointsTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record SystemInfoResponse(string Service, string Version);

    [Fact]
    public async Task System_info_returns_service_name_and_version()
    {
        using var client = factory.CreateClient();

        var info = await client.GetFromJsonAsync<SystemInfoResponse>("/api/system/info", TestContext.Current.CancellationToken);

        info.Should().NotBeNull();
        info!.Service.Should().Be("Vigil.Api");
        info.Version.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Liveness_endpoint_returns_healthy()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/alive", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Be("Healthy");
    }

    [Fact]
    public async Task A_request_produces_a_server_span_exported_through_OpenTelemetry()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(new Uri("/api/system/info", UriKind.Relative), TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        var span = await factory.WaitForSpanAsync(s =>
            s.Kind == ActivityKind.Server && Equals(s.GetTagItem("http.route"), "/api/system/info"));

        span.OperationName.Should().Be("Microsoft.AspNetCore.Hosting.HttpRequestIn");
        span.GetTagItem("http.response.status_code").Should().Be(200);
    }

    [Fact]
    public async Task Health_probes_are_not_traced()
    {
        using var client = factory.CreateClient();

        using var probe = await client.GetAsync(new Uri("/alive", UriKind.Relative), TestContext.Current.CancellationToken);
        probe.StatusCode.Should().Be(HttpStatusCode.OK);

        // A traced request after the probe: once its span is exported, a span of the probe would have been too.
        var traceId = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/system/info", UriKind.Relative));
        request.Headers.Add("traceparent", $"00-{traceId}-{ActivitySpanId.CreateRandom()}-01");
        using var traced = await client.SendAsync(request, TestContext.Current.CancellationToken);
        await factory.WaitForSpanAsync(s => s.Kind == ActivityKind.Server && s.TraceId == traceId);

        factory.ExportedSpans.Snapshot().Should().NotContain(s => Equals(s.GetTagItem("url.path"), "/alive"));
    }
}
