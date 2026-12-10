using System.Collections;
using System.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;

namespace Vigil.Api.Tests;

/// <summary>
/// In-process API host. No database or Temporal server is needed: the Npgsql data source and the
/// Temporal client connect lazily, and these tests never touch them. Every finished span is captured
/// by an OpenTelemetry in-memory exporter.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public SpanCollection ExportedSpans { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:vigildb", "Host=127.0.0.1;Port=1;Database=vigildb;Username=test;Password=test");
        builder.UseSetting("TEMPORAL_ADDRESS", "127.0.0.1:1");
        builder.ConfigureTestServices(services =>
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddInMemoryExporter(ExportedSpans)));
    }

    /// <summary>
    /// Waits until an exported span matches <paramref name="predicate"/> and returns it. A server span ends after the
    /// response has gone out, so it can be exported only after the client already has the response.
    /// </summary>
    public async Task<Activity> WaitForSpanAsync(Func<Activity, bool> predicate, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (true)
        {
            Services.GetRequiredService<TracerProvider>().ForceFlush();
            if (ExportedSpans.Snapshot().FirstOrDefault(predicate) is { } span)
            {
                return span;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("No exported span matched within the timeout.");
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>
/// The exporter's spans, safe to read while requests still finish: the exporter adds from the server's threads, tests
/// read a <see cref="Snapshot"/>.
/// </summary>
public sealed class SpanCollection : ICollection<Activity>
{
    private readonly List<Activity> _spans = [];
    private readonly Lock _lock = new();

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _spans.Count;
            }
        }
    }

    public bool IsReadOnly => false;

    /// <summary>The spans exported so far.</summary>
    public IReadOnlyList<Activity> Snapshot()
    {
        lock (_lock)
        {
            return [.. _spans];
        }
    }

    public void Add(Activity item)
    {
        lock (_lock)
        {
            _spans.Add(item);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _spans.Clear();
        }
    }

    public bool Contains(Activity item)
    {
        lock (_lock)
        {
            return _spans.Contains(item);
        }
    }

    public void CopyTo(Activity[] array, int arrayIndex)
    {
        lock (_lock)
        {
            _spans.CopyTo(array, arrayIndex);
        }
    }

    public bool Remove(Activity item)
    {
        lock (_lock)
        {
            return _spans.Remove(item);
        }
    }

    public IEnumerator<Activity> GetEnumerator() => Snapshot().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
