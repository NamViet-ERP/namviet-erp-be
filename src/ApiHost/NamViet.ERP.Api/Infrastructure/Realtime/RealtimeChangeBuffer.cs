namespace NamViet.ERP.Api.Infrastructure.Realtime;

/// <summary>
/// Request-scoped buffer that stages EF Core entity changes per SaveChanges call,
/// commits them only on success, and drains deduplicated changes at request completion.
/// </summary>
public sealed class RealtimeChangeBuffer : IRealtimeChangeBuffer
{
    private readonly object _sync = new();
    private readonly List<RealtimeEntityChange> _staged = [];
    private readonly List<RealtimeEntityChange> _committed = [];

    public void Stage(IEnumerable<RealtimeEntityChange> changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        lock (_sync)
        {
            _staged.Clear();
            _staged.AddRange(changes);
        }
    }

    public void CommitStaged()
    {
        lock (_sync)
        {
            if (_staged.Count == 0)
                return;

            _committed.AddRange(_staged);
            _staged.Clear();
        }
    }

    public void DiscardStaged()
    {
        lock (_sync)
        {
            _staged.Clear();
        }
    }

    public IReadOnlyList<RealtimeEntityChange> DrainCommitted()
    {
        lock (_sync)
        {
            _staged.Clear();
            if (_committed.Count == 0)
                return [];

            var result = new List<RealtimeEntityChange>(_committed.Count);
            var seen = new HashSet<RealtimeEntityChange>();
            foreach (var change in _committed)
            {
                if (seen.Add(change))
                    result.Add(change);
            }

            _committed.Clear();
            return result;
        }
    }
}
