using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public interface IPurchasePlanCodeGenerator
{
    Task<string> NextAsync(
        string kind = PurchasePlanKinds.Plan,
        string targetScope = PurchaseTargetScopes.Project,
        CancellationToken ct = default);
}

public sealed class PurchasePlanCodeGenerator(WarehouseDbContext db) : IPurchasePlanCodeGenerator
{
    public async Task<string> NextAsync(
        string kind = PurchasePlanKinds.Plan,
        string targetScope = PurchaseTargetScopes.Project,
        CancellationToken ct = default)
    {
        var isFactory = string.Equals(targetScope?.Trim(), PurchaseTargetScopes.Factory, StringComparison.OrdinalIgnoreCase);
        var isAdhoc = string.Equals(kind, PurchasePlanKinds.Adhoc, StringComparison.OrdinalIgnoreCase);

        var prefix = (isFactory, isAdhoc) switch
        {
            (true, true) => "MHPS-NM-",
            (true, false) => "KHMH-NM-",
            (false, true) => "MHPS-",
            (false, false) => "KHMH-",
        };

        var codes = await db.PurchasePlans
            .IgnoreQueryFilters()
            .Select(p => p.Code)
            .Where(c => c.StartsWith(prefix))
            .ToListAsync(ct);

        return SequentialCodeHelper.Format(prefix, SequentialCodeHelper.NextSequence(codes, prefix));
    }
}
