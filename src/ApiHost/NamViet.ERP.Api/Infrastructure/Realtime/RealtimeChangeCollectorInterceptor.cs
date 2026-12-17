using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace NamViet.ERP.Api.Infrastructure.Realtime;

/// <summary>
/// Captures non-sensitive entity mutations across all DbContexts during SaveChanges
/// and feeds them to the request-scoped <see cref="IRealtimeChangeBuffer"/>.
/// </summary>
public sealed class RealtimeChangeCollectorInterceptor(IRealtimeChangeBuffer buffer) : SaveChangesInterceptor
{
    private static readonly string[] EntityKeyCandidateProperties =
    [
        "TicketCode",
        "Code",
        "PlanCode",
        "VoucherCode",
        "LoanCode",
        "ProjectCode",
        "MaterialCode",
        "SupplierCode",
        "Id",
    ];

    private static readonly HashSet<string> IgnoredExactEntityTypes = new(StringComparer.Ordinal)
    {
        "ActivityEvent",
        "SystemErrorLog",
        "RefreshToken",
        "DataProtectionKey",
    };

    private static readonly string[] IgnoredEntityPrefixes =
    [
        "IdentityUserToken",
        "IdentityUserLogin",
        "IdentityUserClaim",
    ];

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        if (eventData.Context is null)
            return base.SavingChanges(eventData, result);

        StageChanges(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is null)
            return base.SavingChangesAsync(eventData, result, cancellationToken);

        StageChanges(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        buffer.CommitStaged();
        return base.SavedChanges(eventData, result);
    }

    public override ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        buffer.CommitStaged();
        return base.SavedChangesAsync(eventData, result, cancellationToken);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        buffer.DiscardStaged();
        base.SaveChangesFailed(eventData);
    }

    public override Task SaveChangesFailedAsync(
        DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        buffer.DiscardStaged();
        return base.SaveChangesFailedAsync(eventData, cancellationToken);
    }

    private void StageChanges(DbContext context)
    {
        var staged = new List<RealtimeEntityChange>();

        foreach (var entry in context.ChangeTracker.Entries())
        {
            var changeKind = entry.State switch
            {
                EntityState.Added => "created",
                EntityState.Modified => "updated",
                EntityState.Deleted => "deleted",
                _ => null,
            };

            if (changeKind is null)
                continue;

            var clrType = entry.Metadata.ClrType;
            if (IsIgnoredEntity(clrType))
                continue;

            var entityType = clrType.Name;
            var values = entry.State == EntityState.Deleted ? entry.OriginalValues : entry.CurrentValues;
            var entityKey = ExtractEntityKey(entry, values);
            var subType = ExtractSubType(entityType, entry, values);

            staged.Add(new RealtimeEntityChange(entityType, changeKind, entityKey, subType));
        }

        buffer.Stage(staged);
    }

    private static bool IsIgnoredEntity(Type clrType)
    {
        var name = clrType.Name;
        if (IgnoredExactEntityTypes.Contains(name))
            return true;

        foreach (var prefix in IgnoredEntityPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static string? ExtractEntityKey(EntityEntry entry, PropertyValues values)
    {
        foreach (var propName in EntityKeyCandidateProperties)
        {
            var prop = entry.Metadata.FindProperty(propName);
            if (prop is null)
                continue;

            // Skip temporary negative IDs generated before database insert.
            if (entry.State == EntityState.Added && entry.Property(prop.Name).IsTemporary)
                continue;

            var formatted = values[prop]?.ToString();
            if (!string.IsNullOrWhiteSpace(formatted))
                return formatted;
        }

        return null;
    }

    private static string? ExtractSubType(string entityType, EntityEntry entry, PropertyValues values)
    {
        if (!string.Equals(entityType, "WarehouseTransaction", StringComparison.Ordinal))
            return null;

        var prop = entry.Metadata.FindProperty("TransactionType");
        return prop is null ? null : values[prop]?.ToString();
    }
}
