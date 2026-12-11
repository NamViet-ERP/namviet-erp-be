using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface IProjectBudgetService
{
    Task<decimal> GetApprovedImportValueAsync(string projectCode, CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, decimal>> GetApprovedImportValuesAsync(
        IReadOnlyList<string> projectCodes,
        CancellationToken ct = default);

    Task<ProjectCostBreakdownDto> GetProjectCostBreakdownAsync(
        string projectCode,
        CancellationToken ct = default);

    Task<IReadOnlyDictionary<string, ProjectCostBreakdownDto>> GetProjectCostBreakdownsAsync(
        IReadOnlyList<string> projectCodes,
        CancellationToken ct = default);

    decimal SumImportValue(WarehouseTransaction transaction);

    Task EnsureImportApprovalWithinBudgetAsync(
        WarehouseTransaction transaction,
        bool confirmOverBudget,
        CancellationToken ct = default);
}

public sealed class ProjectBudgetService(
    WarehouseDbContext db,
    IInventoryDomainService? inventory = null) : IProjectBudgetService
{
    private IInventoryDomainService Inventory => inventory ?? new InventoryDomainService(db);

    public async Task<decimal> GetApprovedImportValueAsync(string projectCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectCode)) return 0m;
        var breakdown = await GetProjectCostBreakdownAsync(projectCode, ct);
        return breakdown.TotalActualCost;
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetApprovedImportValuesAsync(
        IReadOnlyList<string> projectCodes,
        CancellationToken ct = default)
    {
        var breakdowns = await GetProjectCostBreakdownsAsync(projectCodes, ct);
        return breakdowns.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.TotalActualCost,
            StringComparer.OrdinalIgnoreCase);
    }

    public async Task<ProjectCostBreakdownDto> GetProjectCostBreakdownAsync(
        string projectCode,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectCode))
            return new ProjectCostBreakdownDto("", 0m, 0m, 0m, 0m, 0m, 0m, 0m);

        var trimmed = projectCode.Trim();
        var map = await GetProjectCostBreakdownsAsync([trimmed], ct);
        return map.TryGetValue(trimmed, out var dto)
            ? dto
            : new ProjectCostBreakdownDto(trimmed, 0m, 0m, 0m, 0m, 0m, 0m, 0m);
    }

    public async Task<IReadOnlyDictionary<string, ProjectCostBreakdownDto>> GetProjectCostBreakdownsAsync(
        IReadOnlyList<string> projectCodes,
        CancellationToken ct = default)
    {
        if (projectCodes.Count == 0)
            return new Dictionary<string, ProjectCostBreakdownDto>(StringComparer.OrdinalIgnoreCase);

        var codes = projectCodes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
            return new Dictionary<string, ProjectCostBreakdownDto>(StringComparer.OrdinalIgnoreCase);

        var factoryId = await Inventory.GetFactoryWarehouseIdAsync(ct);

        var budgetByCode = (await db.Projects.AsNoTracking()
            .Where(p => codes.Contains(p.ProjectCode))
            .Select(p => new { p.ProjectCode, p.MaterialBudget })
            .ToListAsync(ct))
            .ToDictionary(x => x.ProjectCode, x => x.MaterialBudget, StringComparer.OrdinalIgnoreCase);

        // 1. Direct Material Imports (excluding IssueFromGeneralWarehouse & wh-factory imports)
        var directImportRows = await (
            from item in db.WarehouseTransactionItems.AsNoTracking()
            join txn in db.WarehouseTransactions.AsNoTracking() on item.TicketCode equals txn.TicketCode
            where txn.TransactionType == TransactionType.Import
                  && txn.ApprovalStatus == ApprovalStatus.Approved
                  && txn.BeneficiaryProjectCode != null
                  && codes.Contains(txn.BeneficiaryProjectCode)
                  && !(txn.IsDirectProcurement && txn.WarehouseId != null && txn.WarehouseId != "")
                  && (txn.WarehouseId == null || txn.WarehouseId != factoryId)
            select new { ProjectCode = txn.BeneficiaryProjectCode!, LineValue = item.Quantity * (item.KgPerUnit != null && item.KgPerUnit > 0 ? item.KgPerUnit.Value : 1m) * item.UnitPrice }
        ).ToListAsync(ct);

        var directImportByCode = directImportRows
            .GroupBy(x => x.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.LineValue), StringComparer.OrdinalIgnoreCase);

        // 2. Factory -> Project Transfer / DirectIssue
        var factoryIssuedRows = await (
            from item in db.WarehouseTransactionItems.AsNoTracking()
            join txn in db.WarehouseTransactions.AsNoTracking() on item.TicketCode equals txn.TicketCode
            where txn.TransactionType == TransactionType.Transfer
                  && txn.ApprovalStatus == ApprovalStatus.Approved
                  && txn.FromWarehouseId == factoryId
                  && txn.BeneficiaryProjectCode != null
                  && codes.Contains(txn.BeneficiaryProjectCode)
            select new { ProjectCode = txn.BeneficiaryProjectCode!, LineValue = item.Quantity * (item.KgPerUnit != null && item.KgPerUnit > 0 ? item.KgPerUnit.Value : 1m) * item.UnitPrice }
        ).ToListAsync(ct);

        var factoryIssuedByCode = factoryIssuedRows
            .GroupBy(x => x.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.LineValue), StringComparer.OrdinalIgnoreCase);

        // 3. Project -> Factory Returns
        var factoryReturnedRows = await (
            from item in db.WarehouseTransactionItems.AsNoTracking()
            join txn in db.WarehouseTransactions.AsNoTracking() on item.TicketCode equals txn.TicketCode
            where txn.TransactionType == TransactionType.Transfer
                  && txn.ApprovalStatus == ApprovalStatus.Approved
                  && txn.ToWarehouseId == factoryId
                  && txn.ProjectCode != null
                  && codes.Contains(txn.ProjectCode)
            select new { ProjectCode = txn.ProjectCode!, LineValue = item.Quantity * (item.KgPerUnit != null && item.KgPerUnit > 0 ? item.KgPerUnit.Value : 1m) * item.UnitPrice }
        ).ToListAsync(ct);

        var factoryReturnedByCode = factoryReturnedRows
            .GroupBy(x => x.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.LineValue), StringComparer.OrdinalIgnoreCase);

        // 4. Service & Expense POs (Approved & Placed): max(AcceptedServiceQty * PoPrice, Ordered * PoPrice * paidRatio)
        var placedOrders = await db.PurchaseOrders.AsNoTracking()
            .Include(o => o.Items)
                .ThenInclude(i => i.PlanLine)
            .Where(o =>
                o.ApprovalStatus == PurchaseOrderApprovalStatuses.Approved
                && o.OrderPlacementStatus == PurchaseOrderPlacementStatuses.Placed
                && o.ProjectCode != null
                && codes.Contains(o.ProjectCode))
            .ToListAsync(ct);

        var poCodes = placedOrders.Select(o => o.Code).ToList();
        var paidByPo = poCodes.Count == 0
            ? new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
            : (await db.PurchasePayments.AsNoTracking()
                .Where(p => poCodes.Contains(p.PoCode) && p.Status == PurchasePaymentStatuses.Paid)
                .Select(p => new
                {
                    p.PoCode,
                    EffectivePaid = p.PreVatAmount > 0 ? p.PreVatAmount : p.Amount,
                })
                .ToListAsync(ct))
                .GroupBy(x => x.PoCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Sum(x => x.EffectivePaid), StringComparer.OrdinalIgnoreCase);

        var serviceExpenseByCode = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in placedOrders)
        {
            var projectCode = order.ProjectCode!;
            var paidAmount = paidByPo.GetValueOrDefault(order.Code);
            var paidRatio = order.TotalAmount > 0 ? Math.Min(1m, paidAmount / order.TotalAmount) : 0m;

            foreach (var item in order.Items)
            {
                if (item.PlanLine?.LineType is not (PurchasePlanLineTypes.Service or PurchasePlanLineTypes.Expense))
                    continue;

                var kgFactor = item.KgPerUnit is > 0m ? item.KgPerUnit.Value : 1m;
                var acceptedVal = item.AcceptedServiceQty * kgFactor * item.PoPrice;
                var paidShareVal = (item.Ordered * kgFactor * item.PoPrice) * paidRatio;
                var lineCost = Math.Round(Math.Max(acceptedVal, paidShareVal), 2);
                serviceExpenseByCode[projectCode] = serviceExpenseByCode.GetValueOrDefault(projectCode) + lineCost;
            }
        }

        var result = new Dictionary<string, ProjectCostBreakdownDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in codes)
        {
            var directImport = Math.Round(directImportByCode.GetValueOrDefault(code), 2);
            var factoryIssued = Math.Round(factoryIssuedByCode.GetValueOrDefault(code), 2);
            var factoryReturned = Math.Round(factoryReturnedByCode.GetValueOrDefault(code), 2);
            var serviceExpense = Math.Round(serviceExpenseByCode.GetValueOrDefault(code), 2);
            var totalActual = Math.Round(directImport + factoryIssued - factoryReturned + serviceExpense, 2);
            var budget = budgetByCode.GetValueOrDefault(code, 0m);
            var remaining = budget - totalActual;

            result[code] = new ProjectCostBreakdownDto(
                ProjectCode: code,
                DirectMaterialImportValue: directImport,
                FactoryIssuedValue: factoryIssued,
                FactoryReturnedValue: factoryReturned,
                ServiceExpenseValue: serviceExpense,
                TotalActualCost: totalActual,
                MaterialBudget: budget,
                RemainingBudget: remaining);
        }

        return result;
    }

    public decimal SumImportValue(WarehouseTransaction transaction) =>
        transaction.Items.Sum(i =>
            NamViet.ERP.Api.Application.Mappers.Wms.WmsMapper.ComputeTransactionLineAmount(i.Quantity, i.UnitPrice, i.KgPerUnit));

    public async Task EnsureImportApprovalWithinBudgetAsync(
        WarehouseTransaction transaction,
        bool confirmOverBudget,
        CancellationToken ct = default)
    {
        var projectCode = ResolveProjectCode(transaction);
        if (string.IsNullOrWhiteSpace(projectCode)) return;
        if (PurchaseOrderReceiptService.IsIssueFromGeneralWarehouse(transaction)) return;

        var project = await db.Projects
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.ProjectCode == projectCode, ct);

        if (project is null || project.MaterialBudget <= 0) return;

        var approvedValue = await GetApprovedImportValueAsync(projectCode, ct);
        var importValue = SumImportValue(transaction);
        var projectedTotal = approvedValue + importValue;

        if (projectedTotal <= project.MaterialBudget || confirmOverBudget) return;

        throw new ImportBudgetExceededException(
            projectCode,
            project.MaterialBudget,
            approvedValue,
            importValue,
            projectedTotal - project.MaterialBudget);
    }

    private static string? ResolveProjectCode(WarehouseTransaction transaction) =>
        string.IsNullOrWhiteSpace(transaction.BeneficiaryProjectCode)
            ? transaction.ProjectCode
            : transaction.BeneficiaryProjectCode;
}
