namespace NamViet.ERP.Api.Infrastructure.Realtime;

public interface IRealtimeChangeBuffer
{
    void Stage(IEnumerable<RealtimeEntityChange> changes);
    void CommitStaged();
    void DiscardStaged();
    IReadOnlyList<RealtimeEntityChange> DrainCommitted();
}
