namespace NamViet.ERP.Api.Infrastructure.Realtime;

public sealed record RealtimeEntityChange(
    string EntityType,
    string ChangeKind,
    string? EntityKey = null,
    string? SubType = null);

public sealed record DataChangedBatchDto(
    DateTime OccurredAt,
    Guid? ActorUserId,
    string ActorName,
    IReadOnlyList<RealtimeEntityChange> Changes);
