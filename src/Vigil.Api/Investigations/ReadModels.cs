using Vigil.Contracts.Persistence;
using Vigil.Contracts.Projections;

namespace Vigil.Api.Investigations;

/// <summary>
/// The live read models: every investigation's <see cref="InvestigationProjection"/>, kept up to date incrementally from
/// one global cursor over the event log (sequence numbers commit in order, so reading after the cursor never skips an
/// event). Each read first folds in whatever was appended since the last one. Kept in memory; a restarted API rebuilds
/// from the log, which by construction gives the same projections.
/// </summary>
public sealed class ReadModels(IEventLog log) : IDisposable
{
    public const int PageSize = 1_000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, InvestigationProjection> _projections = new(StringComparer.Ordinal);
    private long _cursor;

    public async Task<IReadOnlyList<InvestigationSummary>> ListAsync(CancellationToken cancellationToken)
    {
        await RefreshAsync(cancellationToken);
        lock (_projections)
        {
            return [.. _projections.Values.Select(p => p.Summary()).OrderByDescending(s => s.StartedAt).ThenBy(s => s.Id, StringComparer.Ordinal)];
        }
    }

    public async Task<InvestigationProjection?> GetAsync(string id, CancellationToken cancellationToken)
    {
        await RefreshAsync(cancellationToken);
        lock (_projections)
        {
            return _projections.GetValueOrDefault(id);
        }
    }

    /// <summary>Whether the investigation exists (has events); refreshes only for an id not seen yet.</summary>
    public async Task<bool> ExistsAsync(string id, CancellationToken cancellationToken)
    {
        lock (_projections)
        {
            if (_projections.ContainsKey(id))
            {
                return true;
            }
        }

        return await GetAsync(id, cancellationToken) is not null;
    }

    public void Dispose() => _gate.Dispose();

    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            while (true)
            {
                var page = await log.ReadAllAsync(_cursor, PageSize, cancellationToken);
                lock (_projections)
                {
                    foreach (var stored in page)
                    {
                        var id = stored.Event.InvestigationId;
                        _projections[id] = InvestigationProjector.Apply(_projections.GetValueOrDefault(id) ?? InvestigationProjection.Empty(id), stored);
                    }
                }

                if (page.Count > 0)
                {
                    _cursor = page[^1].Seq;
                }

                if (page.Count < PageSize)
                {
                    return;
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
