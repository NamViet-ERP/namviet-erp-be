using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Modules.Warehouse.Infrastructure.Services;

public class InventoryDomainService(WarehouseDbContext db) : IInventoryDomainService
{
    public async Task<string> GetGeneralWarehouseIdAsync(CancellationToken ct = default)
    {
        var setting = await db.WmsSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == WmsSettingsKeys.GeneralWarehouseId, ct);

        if (setting is not null && !string.IsNullOrWhiteSpace(setting.Value))
            return setting.Value.Trim().Trim('"');

        return WmsWarehouseIds.General;
    }

    public async Task<string> GetFactoryWarehouseIdAsync(CancellationToken ct = default)
    {
        var setting = await db.WmsSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == WmsSettingsKeys.FactoryWarehouseId, ct);

        if (setting is not null && !string.IsNullOrWhiteSpace(setting.Value))
            return setting.Value.Trim().Trim('"');

        return WmsWarehouseIds.Factory;
    }

    public async Task<decimal> GetAvailableQtyAsync(
        string warehouseId, string materialCode, CancellationToken ct = default)
    {
        var actual = await db.WarehouseInventories
            .AsNoTracking()
            .Where(i => i.WarehouseId == warehouseId && i.MaterialCode == materialCode)
            .Select(i => i.Qty)
            .FirstOrDefaultAsync(ct);

        var holding = await db.InventoryReservations
            .AsNoTracking()
            .Where(r => r.WarehouseId == warehouseId
                        && r.MaterialCode == materialCode
                        && r.Status == ReservationStatus.Holding)
            .SumAsync(r => r.ReservedQty, ct);

        return actual - holding;
    }

    public async Task<decimal> GetProjectAvailableQtyAsync(
        string projectCode,
        string materialCode,
        string? excludeStockDefectTicketCode = null,
        CancellationToken ct = default)
    {
        var inventory = await db.ProjectInventories
            .AsNoTracking()
            .FirstOrDefaultAsync(
                pi => pi.ProjectCode == projectCode && pi.MaterialCode == materialCode, ct);

        var pending = await GetPendingStockDefectQtyByMaterialAsync(
            projectCode, excludeStockDefectTicketCode, ct);
        pending.TryGetValue(materialCode, out var pendingHl);
        var actual = inventory?.ActualInventoryQty ?? 0m;
        var planned = inventory?.PlannedExportQty ?? 0m;
        return actual - planned - pendingHl;
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetPendingStockDefectQtyByMaterialAsync(
        string projectCode,
        string? excludeStockDefectTicketCode = null,
        CancellationToken ct = default)
    {
        var pending = await db.PurchaseDefects
            .AsNoTracking()
            .Include(d => d.Items)
            .Where(d =>
                d.ProjectCode == projectCode
                && d.SourceType == PurchaseDefectSourceTypes.Stock
                && d.Status == PurchaseDefectStatuses.Pending
                && (excludeStockDefectTicketCode == null || d.TicketCode != excludeStockDefectTicketCode))
            .ToListAsync(ct);

        var map = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var hl in pending)
        {
            foreach (var line in hl.Items)
            {
                if (string.IsNullOrWhiteSpace(line.MaterialCode)) continue;
                map[line.MaterialCode] = map.GetValueOrDefault(line.MaterialCode) + line.Quantity;
            }
        }
        return map;
    }

    public async Task<IReadOnlyList<PendingStockDefectHold>> ListPendingStockDefectHoldsAsync(
        CancellationToken ct = default)
    {
        var pending = await db.PurchaseDefects
            .AsNoTracking()
            .Include(d => d.Items)
            .Where(d =>
                d.SourceType == PurchaseDefectSourceTypes.Stock
                && d.Status == PurchaseDefectStatuses.Pending)
            .ToListAsync(ct);

        var map = new Dictionary<(string Project, string Material), decimal>();
        foreach (var hl in pending)
        {
            foreach (var line in hl.Items)
            {
                if (string.IsNullOrWhiteSpace(line.MaterialCode)) continue;
                var key = (hl.ProjectCode, line.MaterialCode);
                map[key] = map.GetValueOrDefault(key) + line.Quantity;
            }
        }

        return map
            .Select(kv => new PendingStockDefectHold(kv.Key.Project, kv.Key.Material, kv.Value))
            .ToList();
    }

    public async Task<ReservationResult> CreateReservationAsync(
        string warehouseId,
        string projectCode,
        string materialCode,
        decimal requestedQty,
        string sourceTicketCode,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestedQty);

        var available = await GetAvailableQtyAsync(warehouseId, materialCode, ct);
        var reservedFromStock = Math.Min(requestedQty, Math.Max(0, available));
        var shortfall = requestedQty - reservedFromStock;

        var projectInventory = await GetOrCreateProjectInventoryAsync(projectCode, materialCode, ct);
        projectInventory.AddPlannedImport(requestedQty);
        if (reservedFromStock > 0)
            projectInventory.AddReserved(reservedFromStock);

        db.InventoryReservations.Add(new InventoryReservation
        {
            WarehouseId = warehouseId,
            ProjectCode = projectCode,
            MaterialCode = materialCode,
            SourceTicketCode = sourceTicketCode,
            ReservedQty = reservedFromStock,
            ExternalQty = shortfall,
            Status = ReservationStatus.Holding
        });

        return new ReservationResult(reservedFromStock, shortfall);
    }

    public async Task FulfillReservationsAsync(string sourceTicketCode, CancellationToken ct = default)
    {
        var reservations = await db.InventoryReservations
            .Where(r => r.SourceTicketCode == sourceTicketCode && r.Status == ReservationStatus.Holding)
            .ToListAsync(ct);

        foreach (var reservation in reservations)
        {
            reservation.Status = ReservationStatus.Fulfilled;
            reservation.FulfilledQty = reservation.ReservedQty;
            reservation.FulfilledAt = DateTime.UtcNow;
            reservation.UpdatedAt = DateTime.UtcNow;

            if (reservation.ReservedQty > 0)
                await AdjustWarehouseQtyAsync(
                    reservation.WarehouseId, reservation.MaterialCode, -reservation.ReservedQty, ct);

            var projectInventory = await GetOrCreateProjectInventoryAsync(
                reservation.ProjectCode, reservation.MaterialCode, ct);

            var fulfilledTotal = reservation.ReservedQty + reservation.ExternalQty;
            projectInventory.ApplyActualImport(fulfilledTotal);
            projectInventory.RemovePlannedImport(fulfilledTotal);
            if (reservation.ReservedQty > 0)
                projectInventory.RemoveReserved(reservation.ReservedQty);
        }
    }

    public async Task CancelReservationsAsync(string sourceTicketCode, CancellationToken ct = default)
    {
        var reservations = await db.InventoryReservations
            .Where(r => r.SourceTicketCode == sourceTicketCode && r.Status == ReservationStatus.Holding)
            .ToListAsync(ct);

        foreach (var reservation in reservations)
        {
            reservation.Status = ReservationStatus.Cancelled;
            reservation.UpdatedAt = DateTime.UtcNow;

            var projectInventory = await GetOrCreateProjectInventoryAsync(
                reservation.ProjectCode, reservation.MaterialCode, ct);
            projectInventory.RemovePlannedImport(reservation.RequestedQty);
            if (reservation.ReservedQty > 0)
                projectInventory.RemoveReserved(reservation.ReservedQty);
        }
    }

    public async Task CreateProjectImportPlannedAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            return;

        foreach (var item in transaction.Items)
        {
            var projectInventory = await GetOrCreateProjectInventoryAsync(
                projectCode, item.MaterialCode, ct);
            projectInventory.AddPlannedImport(item.Quantity);
        }
    }

    public async Task CancelProjectImportPlannedAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            return;

        var inventories = await LoadProjectInventoriesMapAsync(projectCode, transaction.Items, ct);
        foreach (var item in transaction.Items)
        {
            if (inventories.TryGetValue(item.MaterialCode, out var projectInventory))
                projectInventory.RemovePlannedImport(item.Quantity);
        }
    }

    public async Task CreateProjectExportPlannedAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            throw new DomainRuleException("Phiếu xuất dự án yêu cầu mã kho dự án.");

        var pendingHl = await GetPendingStockDefectQtyByMaterialAsync(projectCode, null, ct);
        foreach (var item in transaction.Items)
        {
            var projectInventory = await GetOrCreateProjectInventoryAsync(
                projectCode, item.MaterialCode, ct);
            pendingHl.TryGetValue(item.MaterialCode, out var hold);
            var available = projectInventory.ActualInventoryQty - projectInventory.PlannedExportQty - hold;
            if (item.Quantity > available)
                throw new DomainRuleException(
                    $"Vật tư {item.MaterialCode} vượt tồn khả dụng ({available}).");

            projectInventory.AddPlannedExport(item.Quantity);
        }
    }

    public async Task CancelProjectExportPlannedAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            return;

        var inventories = await LoadProjectInventoriesMapAsync(projectCode, transaction.Items, ct);
        foreach (var item in transaction.Items)
        {
            if (inventories.TryGetValue(item.MaterialCode, out var projectInventory))
                projectInventory.RemovePlannedExport(item.Quantity);
        }
    }

    private async Task<Dictionary<string, ProjectInventory>> LoadProjectInventoriesMapAsync(
        string projectCode,
        IEnumerable<WarehouseTransactionItem> items,
        CancellationToken ct)
    {
        var codes = items
            .Select(i => i.MaterialCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (codes.Count == 0)
            return new Dictionary<string, ProjectInventory>(StringComparer.OrdinalIgnoreCase);

        var rows = await db.ProjectInventories
            .Where(pi => pi.ProjectCode == projectCode && codes.Contains(pi.MaterialCode))
            .ToListAsync(ct);

        return rows.ToDictionary(pi => pi.MaterialCode, StringComparer.OrdinalIgnoreCase);
    }

    public async Task ApplyApprovedImportAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        if (transaction.IsDirectProcurement)
        {
            if (!string.IsNullOrWhiteSpace(transaction.WarehouseId))
                await DeductSourceWarehouseAsync(transaction, ct);
            await ApplyDirectIssueAsync(transaction, ct);
            return;
        }

        var hasReservations = await db.InventoryReservations
            .AnyAsync(r => r.SourceTicketCode == transaction.TicketCode, ct);

        if (hasReservations)
        {
            await FulfillReservationsAsync(transaction.TicketCode, ct);
            return;
        }

        var projectCode = transaction.BeneficiaryProjectCode ?? transaction.ProjectCode;
        if (!string.IsNullOrWhiteSpace(projectCode))
        {
            foreach (var item in transaction.Items)
            {
                var projectInventory = await GetOrCreateProjectInventoryAsync(
                    projectCode, item.MaterialCode, ct);
                projectInventory.ApplyActualImport(item.Quantity);
                var removePlanned = Math.Min(item.Quantity, projectInventory.PlannedImportQty);
                if (removePlanned > 0)
                    projectInventory.RemovePlannedImport(removePlanned);
            }
            return;
        }

        var factoryWarehouseId = await GetFactoryWarehouseIdAsync(ct);
        if (!string.IsNullOrWhiteSpace(transaction.WarehouseId)
            && string.Equals(transaction.WarehouseId.Trim(), factoryWarehouseId, StringComparison.OrdinalIgnoreCase))
        {
            await EnsureFactoryWarehouseAsync(factoryWarehouseId, ct);
            foreach (var item in transaction.Items)
                await AdjustWarehouseQtyAsync(factoryWarehouseId, item.MaterialCode, item.Quantity, ct);
            return;
        }

        throw new DomainRuleException(
            "Phiếu nhập phải gắn kho dự án. Nhập kho không cộng tồn Kho tồn.");
    }

    public async Task ReverseApprovedImportAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        if (transaction.IsDirectProcurement)
        {
            if (!string.IsNullOrWhiteSpace(transaction.WarehouseId))
            {
                foreach (var item in transaction.Items)
                {
                    if (item.Quantity > 0)
                        await AdjustWarehouseQtyAsync(transaction.WarehouseId, item.MaterialCode, item.Quantity, ct);
                }
            }
            await ReverseDirectIssueAsync(transaction, ct);
            return;
        }

        var fulfilledReservations = await db.InventoryReservations
            .Where(r => r.SourceTicketCode == transaction.TicketCode && r.Status == ReservationStatus.Fulfilled)
            .ToListAsync(ct);

        if (fulfilledReservations.Count > 0)
        {
            await ReverseFulfilledReservationsAsync(transaction.TicketCode, fulfilledReservations, ct);
            return;
        }

        var projectCode = transaction.BeneficiaryProjectCode ?? transaction.ProjectCode;
        if (!string.IsNullOrWhiteSpace(projectCode))
        {
            await EnsureProjectAvailableForReversalAsync(
                projectCode,
                transaction.Items.Select(i => (i.MaterialCode, i.Quantity)),
                transaction.TicketCode,
                ct);

            foreach (var item in transaction.Items)
            {
                var projectInventory = await db.ProjectInventories
                    .FirstOrDefaultAsync(pi => pi.ProjectCode == projectCode && pi.MaterialCode == item.MaterialCode, ct)
                    ?? throw new DomainRuleException(
                        $"Không tìm thấy tồn dự án '{projectCode}' cho vật tư '{item.MaterialCode}'.");
                projectInventory.ReverseActualImport(item.Quantity);
            }
            return;
        }

        var factoryWarehouseId = await GetFactoryWarehouseIdAsync(ct);
        if (!string.IsNullOrWhiteSpace(transaction.WarehouseId)
            && string.Equals(transaction.WarehouseId.Trim(), factoryWarehouseId, StringComparison.OrdinalIgnoreCase))
        {
            await EnsureWarehouseAvailableForReversalAsync(
                factoryWarehouseId,
                transaction.Items.Select(i => (i.MaterialCode, i.Quantity)),
                transaction.TicketCode,
                "Kho vật tư phụ",
                ct);

            foreach (var item in transaction.Items)
                await AdjustWarehouseQtyAsync(factoryWarehouseId, item.MaterialCode, -item.Quantity, ct);
            return;
        }

        throw new DomainRuleException(
            "Phiếu nhập phải gắn kho dự án hoặc Kho vật tư phụ để hủy duyệt.");
    }

    public async Task ApplyApprovedExportAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (!string.IsNullOrWhiteSpace(projectCode))
        {
            var pendingHl = await GetPendingStockDefectQtyByMaterialAsync(projectCode, null, ct);
            foreach (var item in transaction.Items)
            {
                var projectInventory = await GetOrCreateProjectInventoryAsync(
                    projectCode, item.MaterialCode, ct);
                pendingHl.TryGetValue(item.MaterialCode, out var hold);
                var available = projectInventory.ActualInventoryQty - hold;
                if (item.Quantity > available)
                    throw new DomainRuleException(
                        $"Vật tư {item.MaterialCode} vượt tồn khả dụng ({available}).");

                var removePlanned = Math.Min(item.Quantity, projectInventory.PlannedExportQty);
                if (removePlanned > 0)
                    projectInventory.RemovePlannedExport(removePlanned);

                projectInventory.ApplyActualExport(item.Quantity);
            }
            return;
        }

        if (string.IsNullOrEmpty(transaction.WarehouseId))
            return;

        foreach (var item in transaction.Items)
            await AdjustWarehouseQtyAsync(
                transaction.WarehouseId, item.MaterialCode, -item.Quantity, ct);
    }

    public async Task ReverseApprovedExportAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (!string.IsNullOrWhiteSpace(projectCode))
        {
            foreach (var item in transaction.Items)
            {
                var projectInventory = await db.ProjectInventories
                    .FirstOrDefaultAsync(pi => pi.ProjectCode == projectCode && pi.MaterialCode == item.MaterialCode, ct)
                    ?? throw new DomainRuleException(
                        $"Không tìm thấy tồn dự án '{projectCode}' cho vật tư '{item.MaterialCode}'.");
                projectInventory.ReverseActualExport(item.Quantity);
                projectInventory.AddPlannedExport(item.Quantity);
            }
            return;
        }

        if (string.IsNullOrEmpty(transaction.WarehouseId))
            return;

        foreach (var item in transaction.Items)
            await AdjustWarehouseQtyAsync(
                transaction.WarehouseId, item.MaterialCode, item.Quantity, ct);
    }

    public async Task ApplyDirectIssueAsync(
        WarehouseTransaction importTransaction, CancellationToken ct = default)
    {
        var projectCode = importTransaction.BeneficiaryProjectCode
            ?? importTransaction.ProjectCode
            ?? throw new DomainRuleException("Direct Issue yêu cầu mã dự án thụ hưởng.");

        var exportTransaction = await FindLinkedDirectExportAsync(importTransaction, ct);
        if (exportTransaction is null)
        {
            var exportTicketCode = await TicketCodeAllocator.NextAsync(
                db, TransactionType.Export, ct);

            exportTransaction = BuildDirectExport(
                importTransaction,
                projectCode,
                exportTicketCode,
                ApprovalStatus.Approved);
            db.WarehouseTransactions.Add(exportTransaction);
        }
        else
        {
            SyncDirectExportFromImport(exportTransaction, importTransaction, projectCode);
            exportTransaction.ApprovalStatus = ApprovalStatus.Approved;
            exportTransaction.WarehouseApprovalStatus = importTransaction.WarehouseApprovalStatus;
            exportTransaction.ApprovedById = importTransaction.ApprovedById;
            exportTransaction.ApprovedByName = importTransaction.ApprovedByName;
            exportTransaction.ApprovedAt = importTransaction.ApprovedAt ?? DateTime.UtcNow;
            exportTransaction.UpdatedAt = DateTime.UtcNow;
        }

        importTransaction.LinkedTicketCode = exportTransaction.TicketCode;
        exportTransaction.LinkedTicketCode = importTransaction.TicketCode;

        foreach (var item in importTransaction.Items)
        {
            var projectInventory = await GetOrCreateProjectInventoryAsync(
                projectCode, item.MaterialCode, ct);
            var removePlanned = Math.Min(item.Quantity, projectInventory.PlannedImportQty);
            if (removePlanned > 0)
                projectInventory.RemovePlannedImport(removePlanned);
            projectInventory.ApplyActualImport(item.Quantity);
            projectInventory.ApplyActualExport(item.Quantity);
        }
    }

    public async Task EnsurePendingDirectExportAsync(
        WarehouseTransaction importTransaction, CancellationToken ct = default)
    {
        if (!importTransaction.IsDirectProcurement)
            return;
        if (importTransaction.ApprovalStatus != ApprovalStatus.Pending)
            return;

        var projectCode = importTransaction.BeneficiaryProjectCode
            ?? importTransaction.ProjectCode
            ?? throw new DomainRuleException("Xuất thẳng yêu cầu mã dự án.");

        var existing = await FindLinkedDirectExportAsync(importTransaction, ct);
        if (existing is not null)
        {
            SyncDirectExportFromImport(existing, importTransaction, projectCode);
            importTransaction.LinkedTicketCode = existing.TicketCode;
            existing.LinkedTicketCode = importTransaction.TicketCode;
            return;
        }

        var exportTicketCode = await TicketCodeAllocator.NextAsync(
            db, TransactionType.Export, ct);
        var exportTransaction = BuildDirectExport(
            importTransaction,
            projectCode,
            exportTicketCode,
            ApprovalStatus.Pending);
        db.WarehouseTransactions.Add(exportTransaction);
        importTransaction.LinkedTicketCode = exportTicketCode;
    }

    public async Task HealPendingDirectExportsAsync(CancellationToken ct = default)
    {
        var pendingDirects = await db.WarehouseTransactions
            .Include(t => t.Items)
            .Where(t => t.TransactionType == TransactionType.Import
                        && t.IsDirectProcurement
                        && t.ApprovalStatus == ApprovalStatus.Pending)
            .ToListAsync(ct);

        foreach (var import in pendingDirects)
            await EnsurePendingDirectExportAsync(import, ct);

        if (pendingDirects.Count > 0)
            await db.SaveChangesAsync(ct);
    }

    private async Task<WarehouseTransaction?> FindLinkedDirectExportAsync(
        WarehouseTransaction importTransaction, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(importTransaction.LinkedTicketCode))
        {
            var byCode = await db.WarehouseTransactions
                .Include(t => t.Items)
                .FirstOrDefaultAsync(
                    t => t.TransactionType == TransactionType.Export
                         && t.TicketCode == importTransaction.LinkedTicketCode,
                    ct);
            if (byCode is not null)
                return byCode;
        }

        return await db.WarehouseTransactions
            .Include(t => t.Items)
            .FirstOrDefaultAsync(
                t => t.TransactionType == TransactionType.Export
                     && t.LinkedTicketCode == importTransaction.TicketCode,
                ct);
    }

    private static WarehouseTransaction BuildDirectExport(
        WarehouseTransaction importTransaction,
        string projectCode,
        string exportTicketCode,
        ApprovalStatus status)
    {
        var approved = status == ApprovalStatus.Approved;
        return new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = exportTicketCode,
            TransactionType = TransactionType.Export,
            ProjectCode = projectCode,
            BeneficiaryProjectCode = projectCode,
            WarehouseId = importTransaction.WarehouseId,
            SoCode = importTransaction.ReferenceCode,
            LinkedTicketCode = importTransaction.TicketCode,
            IsDirectProcurement = true,
            ApprovalStatus = status,
            WarehouseApprovalStatus = approved
                ? importTransaction.WarehouseApprovalStatus
                : WarehouseKeeperApprovalStatus.Pending,
            ApprovedById = approved ? importTransaction.ApprovedById : null,
            ApprovedByName = approved ? importTransaction.ApprovedByName : null,
            ApprovedAt = approved ? (importTransaction.ApprovedAt ?? DateTime.UtcNow) : null,
            CreatedById = importTransaction.CreatedById,
            CreatedByName = importTransaction.CreatedByName,
            Notes = string.IsNullOrWhiteSpace(importTransaction.Notes)
                ? $"Xuất thẳng công trường từ {importTransaction.TicketCode}"
                : importTransaction.Notes,
            Items = CloneDirectExportItems(importTransaction, exportTicketCode),
        };
    }

    private void SyncDirectExportFromImport(
        WarehouseTransaction exportTransaction,
        WarehouseTransaction importTransaction,
        string projectCode)
    {
        exportTransaction.ProjectCode = projectCode;
        exportTransaction.BeneficiaryProjectCode = projectCode;
        exportTransaction.WarehouseId = importTransaction.WarehouseId;
        exportTransaction.SoCode = importTransaction.ReferenceCode;
        exportTransaction.IsDirectProcurement = true;
        if (exportTransaction.Items.Count > 0)
            db.WarehouseTransactionItems.RemoveRange(exportTransaction.Items);
        exportTransaction.Items = CloneDirectExportItems(importTransaction, exportTransaction.TicketCode);
    }

    private static List<WarehouseTransactionItem> CloneDirectExportItems(
        WarehouseTransaction importTransaction,
        string exportTicketCode) =>
        importTransaction.Items.Select(i =>
        {
            var clone = new WarehouseTransactionItem
            {
                TicketCode = exportTicketCode,
                MaterialCode = i.MaterialCode,
                Quantity = i.Quantity,
                UnitPrice = i.UnitPrice,
                ConstructionPhase = i.ConstructionPhase,
                Notes = i.Notes
            };
            TransactionItemHelper.CopySnapshots(i, clone);
            return clone;
        }).ToList();

    public async Task ApplyTransferAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(transaction.FromWarehouseId) || string.IsNullOrEmpty(transaction.ToWarehouseId))
            return;

        foreach (var item in transaction.Items)
        {
            var available = await GetAvailableQtyAsync(
                transaction.FromWarehouseId, item.MaterialCode, ct);
            if (item.Quantity > available)
                throw new DomainRuleException(
                    $"Vật tư {item.MaterialCode} vượt tồn khả dụng tại kho nguồn ({available}).");

            await AdjustWarehouseQtyAsync(
                transaction.FromWarehouseId, item.MaterialCode, -item.Quantity, ct);
            await AdjustWarehouseQtyAsync(
                transaction.ToWarehouseId, item.MaterialCode, item.Quantity, ct);
        }
    }

    public async Task ReverseTransferAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(transaction.FromWarehouseId) || string.IsNullOrEmpty(transaction.ToWarehouseId))
            return;

        await EnsureWarehouseAvailableForReversalAsync(
            transaction.ToWarehouseId,
            transaction.Items.Select(i => (i.MaterialCode, i.Quantity)),
            transaction.TicketCode,
            "kho đích",
            ct);

        foreach (var item in transaction.Items)
        {
            await AdjustWarehouseQtyAsync(
                transaction.ToWarehouseId, item.MaterialCode, -item.Quantity, ct);
            await AdjustWarehouseQtyAsync(
                transaction.FromWarehouseId, item.MaterialCode, item.Quantity, ct);
        }
    }

    public async Task ApplyReturnToGeneralAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            throw new DomainRuleException("Phiếu hoàn trả yêu cầu mã kho dự án.");

        var generalWarehouseId = await GetGeneralWarehouseIdAsync(ct);
        await EnsureGeneralWarehouseAsync(generalWarehouseId, ct);
        transaction.ToWarehouseId = generalWarehouseId;

        var materialCodes = transaction.Items
            .Select(i => i.MaterialCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var pricingMap = await GetProjectLatestImportPricingBatchAsync(projectCode, materialCodes, ct);

        var pendingHl = await GetPendingStockDefectQtyByMaterialAsync(projectCode, null, ct);
        foreach (var item in transaction.Items)
        {
            var projectInventory = await GetOrCreateProjectInventoryAsync(
                projectCode, item.MaterialCode, ct);
            pendingHl.TryGetValue(item.MaterialCode, out var hold);
            var available = projectInventory.ActualInventoryQty - hold;
            if (item.Quantity > available)
                throw new DomainRuleException(
                    $"Vật tư {item.MaterialCode} vượt tồn khả dụng ({available}).");

            var removePlanned = Math.Min(item.Quantity, projectInventory.PlannedExportQty);
            if (removePlanned > 0)
                projectInventory.RemovePlannedExport(removePlanned);

            pricingMap.TryGetValue(item.MaterialCode.Trim(), out var pricing);
            item.UnitPrice = pricing.UnitPrice;
            item.KgPerUnit = pricing.KgPerUnit;

            projectInventory.ApplyActualExport(item.Quantity);
            await AdjustWarehouseQtyAsync(generalWarehouseId, item.MaterialCode, item.Quantity, ct);
        }
    }

    public async Task ReverseReturnToGeneralAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            throw new DomainRuleException("Phiếu hoàn trả yêu cầu mã kho dự án.");

        var generalWarehouseId = !string.IsNullOrWhiteSpace(transaction.ToWarehouseId)
            ? transaction.ToWarehouseId
            : await GetGeneralWarehouseIdAsync(ct);

        await EnsureWarehouseAvailableForReversalAsync(
            generalWarehouseId,
            transaction.Items.Select(i => (i.MaterialCode, i.Quantity)),
            transaction.TicketCode,
            "Kho tồn",
            ct);

        foreach (var item in transaction.Items)
        {
            var projectInventory = await db.ProjectInventories
                .FirstOrDefaultAsync(pi => pi.ProjectCode == projectCode && pi.MaterialCode == item.MaterialCode, ct)
                ?? throw new DomainRuleException(
                    $"Không tìm thấy tồn dự án '{projectCode}' cho vật tư '{item.MaterialCode}'.");
            projectInventory.ReverseActualExport(item.Quantity);
            projectInventory.AddPlannedExport(item.Quantity);
            await AdjustWarehouseQtyAsync(generalWarehouseId, item.MaterialCode, -item.Quantity, ct);
        }
    }

    public async Task ApplyFactoryToProjectAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var factoryId = await GetFactoryWarehouseIdAsync(ct);
        var targetProjectCode = transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(targetProjectCode))
            throw new DomainRuleException("Phiếu xuất từ Kho vật tư phụ yêu cầu mã dự án đích.");

        await EnsureActiveTargetProjectAsync(targetProjectCode, ct);
        await EnsureFactoryWarehouseAsync(factoryId, ct);

        var planLines = await LoadTransferPlanLinesAsync(transaction, ct);
        var materialCodes = transaction.Items
            .Select(i => i.MaterialCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var latestPricing = await GetFactoryLatestImportPricingBatchAsync(materialCodes, ct);

        var quotas = materialCodes.Count == 0
            ? new Dictionary<string, ConsumableQuota>(StringComparer.OrdinalIgnoreCase)
            : (await db.ConsumableQuotas
                .Where(q => q.ProjectCode == targetProjectCode && materialCodes.Contains(q.MaterialCode))
                .ToListAsync(ct))
                .ToDictionary(q => q.MaterialCode, StringComparer.OrdinalIgnoreCase);

        var deductedByMaterial = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in transaction.Items)
        {
            var available = await GetAvailableQtyAsync(factoryId, item.MaterialCode, ct);
            var remainingFactory = available - deductedByMaterial.GetValueOrDefault(item.MaterialCode);
            if (item.Quantity > remainingFactory)
                throw new DomainRuleException(
                    $"Vật tư '{item.MaterialCode}' vượt tồn khả dụng tại Kho vật tư phụ (khả dụng {remainingFactory:0.##}, cần {item.Quantity:0.##}).");

            latestPricing.TryGetValue(item.MaterialCode.Trim(), out var pricing);
            var effectivePrice = pricing.UnitPrice * (pricing.KgPerUnit is > 0m ? pricing.KgPerUnit.Value : 1m);
            if (effectivePrice <= 0m)
                throw new DomainRuleException(
                    $"Vật tư '{item.MaterialCode}' chưa có đơn giá nhập Kho vật tư phụ (giá nhập gần nhất) để tính giá vốn xuất cho dự án.");

            item.UnitPrice = pricing.UnitPrice;
            item.KgPerUnit = pricing.KgPerUnit;

            await AdjustWarehouseQtyAsync(factoryId, item.MaterialCode, -item.Quantity, ct);
            deductedByMaterial[item.MaterialCode] =
                deductedByMaterial.GetValueOrDefault(item.MaterialCode) + item.Quantity;

            if (!transaction.IsFactoryDirectIssue)
            {
                var projectInventory = await GetOrCreateProjectInventoryAsync(
                    targetProjectCode, item.MaterialCode, ct);
                projectInventory.ApplyActualImport(item.Quantity);
            }

            if (item.PurchasePlanLineId is int planLineId)
                ApplyPlanLineAllocation(planLines, planLineId, item.Quantity, targetProjectCode, "Kho vật tư phụ", isFactory: true);

            if (quotas.TryGetValue(item.MaterialCode, out var quota))
            {
                quota.IssuedQty += item.Quantity;
                quota.UpdatedAt = DateTime.UtcNow;
            }
        }
    }

    public async Task ReverseFactoryToProjectAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var factoryId = !string.IsNullOrWhiteSpace(transaction.FromWarehouseId)
            ? transaction.FromWarehouseId
            : await GetFactoryWarehouseIdAsync(ct);
        var targetProjectCode = transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(targetProjectCode))
            throw new DomainRuleException("Phiếu xuất từ Kho vật tư phụ yêu cầu mã dự án đích.");

        if (!transaction.IsFactoryDirectIssue)
        {
            await EnsureProjectAvailableForReversalAsync(
                targetProjectCode,
                transaction.Items.Select(i => (i.MaterialCode, i.Quantity)),
                transaction.TicketCode,
                ct);
        }

        var planLines = await LoadTransferPlanLinesAsync(transaction, ct, includePlan: false);

        var materialCodes = transaction.Items
            .Select(i => i.MaterialCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var quotas = materialCodes.Count == 0
            ? new Dictionary<string, ConsumableQuota>(StringComparer.OrdinalIgnoreCase)
            : (await db.ConsumableQuotas
                .Where(q => q.ProjectCode == targetProjectCode && materialCodes.Contains(q.MaterialCode))
                .ToListAsync(ct))
                .ToDictionary(q => q.MaterialCode, StringComparer.OrdinalIgnoreCase);

        foreach (var item in transaction.Items)
        {
            await AdjustWarehouseQtyAsync(factoryId, item.MaterialCode, item.Quantity, ct);

            if (!transaction.IsFactoryDirectIssue)
            {
                var projectInventory = await db.ProjectInventories
                    .FirstOrDefaultAsync(
                        pi => pi.ProjectCode == targetProjectCode && pi.MaterialCode == item.MaterialCode, ct)
                    ?? throw new DomainRuleException(
                        $"Không tìm thấy tồn dự án '{targetProjectCode}' cho vật tư '{item.MaterialCode}'.");
                projectInventory.ReverseActualImport(item.Quantity);
            }

            if (item.PurchasePlanLineId is int planLineId && planLines.TryGetValue(planLineId, out var planLine))
                ReversePlanLineAllocation(planLine, item.Quantity, isFactory: true);

            if (quotas.TryGetValue(item.MaterialCode, out var quota))
            {
                quota.IssuedQty = Math.Max(0m, quota.IssuedQty - item.Quantity);
                quota.UpdatedAt = DateTime.UtcNow;
            }
        }
    }

    public async Task ApplyGeneralToProjectAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var generalId = await GetGeneralWarehouseIdAsync(ct);
        var targetProjectCode = transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(targetProjectCode))
            throw new DomainRuleException("Phiếu chuyển từ Kho tồn yêu cầu mã dự án đích.");

        await EnsureActiveTargetProjectAsync(targetProjectCode, ct);
        await EnsureGeneralWarehouseAsync(generalId, ct);

        var planLines = await LoadTransferPlanLinesAsync(transaction, ct);
        var materialCodes = transaction.Items
            .Select(i => i.MaterialCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pricingMap = await GetGeneralLatestImportPricingBatchAsync(materialCodes, ct);
        var deductedByMaterial = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in transaction.Items)
        {
            var available = await GetAvailableQtyAsync(generalId, item.MaterialCode, ct);
            var remainingGeneral = available - deductedByMaterial.GetValueOrDefault(item.MaterialCode);
            if (item.Quantity > remainingGeneral)
                throw new DomainRuleException(
                    $"Vật tư '{item.MaterialCode}' vượt tồn khả dụng tại Kho tồn (khả dụng {remainingGeneral:0.##}, cần {item.Quantity:0.##}).");

            pricingMap.TryGetValue(item.MaterialCode.Trim(), out var pricing);
            item.UnitPrice = pricing.UnitPrice;
            item.KgPerUnit = pricing.KgPerUnit;

            await AdjustWarehouseQtyAsync(generalId, item.MaterialCode, -item.Quantity, ct);
            deductedByMaterial[item.MaterialCode] =
                deductedByMaterial.GetValueOrDefault(item.MaterialCode) + item.Quantity;

            var projectInventory = await GetOrCreateProjectInventoryAsync(
                targetProjectCode, item.MaterialCode, ct);
            projectInventory.ApplyActualImport(item.Quantity);

            if (item.PurchasePlanLineId is int planLineId)
                ApplyPlanLineAllocation(planLines, planLineId, item.Quantity, targetProjectCode, "Kho tồn", isFactory: false);
        }
    }

    public async Task ReverseGeneralToProjectAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var generalId = !string.IsNullOrWhiteSpace(transaction.FromWarehouseId)
            ? transaction.FromWarehouseId
            : await GetGeneralWarehouseIdAsync(ct);
        var targetProjectCode = transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(targetProjectCode))
            throw new DomainRuleException("Phiếu chuyển từ Kho tồn yêu cầu mã dự án đích.");

        await EnsureProjectAvailableForReversalAsync(
            targetProjectCode,
            transaction.Items.Select(i => (i.MaterialCode, i.Quantity)),
            transaction.TicketCode,
            ct);

        var planLines = await LoadTransferPlanLinesAsync(transaction, ct, includePlan: false);

        foreach (var item in transaction.Items)
        {
            await AdjustWarehouseQtyAsync(generalId, item.MaterialCode, item.Quantity, ct);

            var projectInventory = await db.ProjectInventories
                .FirstOrDefaultAsync(
                    pi => pi.ProjectCode == targetProjectCode && pi.MaterialCode == item.MaterialCode, ct)
                ?? throw new DomainRuleException(
                    $"Không tìm thấy tồn dự án '{targetProjectCode}' cho vật tư '{item.MaterialCode}'.");
            projectInventory.ReverseActualImport(item.Quantity);

            if (item.PurchasePlanLineId is int planLineId && planLines.TryGetValue(planLineId, out var planLine))
                ReversePlanLineAllocation(planLine, item.Quantity, isFactory: false);
        }
    }

    private async Task EnsureActiveTargetProjectAsync(string targetProjectCode, CancellationToken ct)
    {
        var targetProject = await db.Projects
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.ProjectCode == targetProjectCode, ct);
        if (targetProject is null)
            throw new DomainRuleException($"Không tìm thấy kho dự án đích '{targetProjectCode}'.");
        if (targetProject.Status != ProjectStatus.Active)
            throw new DomainRuleException($"Kho dự án đích '{targetProjectCode}' không ở trạng thái Active.");
    }

    private async Task<Dictionary<int, PurchasePlanLine>> LoadTransferPlanLinesAsync(
        WarehouseTransaction transaction,
        CancellationToken ct,
        bool includePlan = true)
    {
        var planLineIds = transaction.Items
            .Where(i => i.PurchasePlanLineId.HasValue)
            .Select(i => i.PurchasePlanLineId!.Value)
            .Distinct()
            .ToList();

        if (planLineIds.Count == 0)
            return new Dictionary<int, PurchasePlanLine>();

        var query = db.PurchasePlanLines.AsQueryable();
        if (includePlan)
            query = query.Include(l => l.Plan);

        return await query
            .Where(l => planLineIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id, ct);
    }

    private static void ApplyPlanLineAllocation(
        Dictionary<int, PurchasePlanLine> planLines,
        int planLineId,
        decimal quantity,
        string targetProjectCode,
        string sourceWarehouseLabel,
        bool isFactory)
    {
        if (!planLines.TryGetValue(planLineId, out var planLine))
            throw new DomainRuleException($"Không tìm thấy dòng KHMH #{planLineId}.");

        if (!string.Equals(planLine.Plan.ProjectCode, targetProjectCode, StringComparison.OrdinalIgnoreCase))
            throw new DomainRuleException(
                $"Dòng KHMH #{planLineId} không thuộc dự án '{targetProjectCode}'.");

        if (!PurchasePlanStatuses.CanCreatePurchaseOrder(planLine.Plan.Status))
            throw new DomainRuleException(
                $"KHMH '{planLine.PlanCode}' chưa được duyệt, không thể cấp vật tư từ {sourceWarehouseLabel}.");

        if (quantity > planLine.RemainingOrderableQty)
            throw new DomainRuleException(
                $"Số lượng cấp cho dòng KHMH #{planLine.LineNo} vượt phần còn lại ({planLine.RemainingOrderableQty:0.##}).");

        if (isFactory)
            planLine.FactoryIssuedQty += quantity;
        else
            planLine.GeneralIssuedQty += quantity;

        var totalAllocated = planLine.OrderedQty + planLine.FactoryIssuedQty + planLine.GeneralIssuedQty;
        if (totalAllocated >= planLine.Quantity && planLine.Quantity > 0)
        {
            var totalDelivered = planLine.ReceivedQty + planLine.DefectQty + planLine.FactoryIssuedQty + planLine.GeneralIssuedQty;
            planLine.PurchaseStatus = totalDelivered >= planLine.Quantity
                ? PurchaseLineStatuses.Delivered
                : PurchaseLineStatuses.PartialDelivery;
        }
    }

    private static void ReversePlanLineAllocation(PurchasePlanLine planLine, decimal quantity, bool isFactory)
    {
        if (isFactory)
            planLine.FactoryIssuedQty = Math.Max(0m, planLine.FactoryIssuedQty - quantity);
        else
            planLine.GeneralIssuedQty = Math.Max(0m, planLine.GeneralIssuedQty - quantity);

        var totalClosed = planLine.ReceivedQty + planLine.DefectQty + planLine.FactoryIssuedQty + planLine.GeneralIssuedQty;
        if (totalClosed >= planLine.Quantity && planLine.Quantity > 0)
            planLine.PurchaseStatus = PurchaseLineStatuses.Delivered;
        else if (totalClosed > 0)
            planLine.PurchaseStatus = PurchaseLineStatuses.PartialDelivery;
        else if (planLine.OrderedQty > 0)
            planLine.PurchaseStatus = PurchaseLineStatuses.Ordered;
        else
            planLine.PurchaseStatus = PurchaseLineStatuses.NotPurchased;
    }

    public async Task ApplyReturnToFactoryAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            throw new DomainRuleException("Phiếu hoàn trả yêu cầu mã kho dự án.");

        var factoryId = await GetFactoryWarehouseIdAsync(ct);
        await EnsureFactoryWarehouseAsync(factoryId, ct);
        transaction.ToWarehouseId = factoryId;

        var materialCodes = transaction.Items
            .Select(i => i.MaterialCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var latestPricing = await GetFactoryLatestImportPricingBatchAsync(materialCodes, ct);

        var pendingHl = await GetPendingStockDefectQtyByMaterialAsync(projectCode, null, ct);
        foreach (var item in transaction.Items)
        {
            var projectInventory = await GetOrCreateProjectInventoryAsync(
                projectCode, item.MaterialCode, ct);
            pendingHl.TryGetValue(item.MaterialCode, out var hold);
            var available = projectInventory.ActualInventoryQty - hold;
            if (item.Quantity > available)
                throw new DomainRuleException(
                    $"Vật tư {item.MaterialCode} vượt tồn khả dụng ({available}).");

            var removePlanned = Math.Min(item.Quantity, projectInventory.PlannedExportQty);
            if (removePlanned > 0)
                projectInventory.RemovePlannedExport(removePlanned);

            projectInventory.ApplyActualExport(item.Quantity);
            await AdjustWarehouseQtyAsync(factoryId, item.MaterialCode, item.Quantity, ct);

            if (latestPricing.TryGetValue(item.MaterialCode.Trim(), out var pricing) && pricing.UnitPrice > 0m)
            {
                item.UnitPrice = pricing.UnitPrice;
                item.KgPerUnit = pricing.KgPerUnit;
            }
            else
            {
                var fallback = await db.WarehouseTransactionItems
                    .AsNoTracking()
                    .Where(i =>
                        i.MaterialCode == item.MaterialCode
                        && i.UnitPrice > 0
                        && i.Transaction.TransactionType == TransactionType.Transfer
                        && i.Transaction.ApprovalStatus == ApprovalStatus.Approved
                        && i.Transaction.FromWarehouseId == factoryId
                        && i.Transaction.BeneficiaryProjectCode == projectCode)
                    .OrderByDescending(i => i.Transaction.ApprovedAt ?? i.Transaction.CreatedAt)
                    .ThenByDescending(i => i.Transaction.Id)
                    .ThenByDescending(i => i.Id)
                    .Select(i => new { i.UnitPrice, i.KgPerUnit })
                    .FirstOrDefaultAsync(ct);

                item.UnitPrice = fallback?.UnitPrice ?? 0m;
                item.KgPerUnit = fallback?.KgPerUnit is > 0m ? fallback.KgPerUnit : null;
            }
        }
    }

    public async Task ReverseReturnToFactoryAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            throw new DomainRuleException("Phiếu hoàn trả yêu cầu mã kho dự án.");

        var factoryId = !string.IsNullOrWhiteSpace(transaction.ToWarehouseId)
            ? transaction.ToWarehouseId
            : await GetFactoryWarehouseIdAsync(ct);

        await EnsureWarehouseAvailableForReversalAsync(
            factoryId,
            transaction.Items.Select(i => (i.MaterialCode, i.Quantity)),
            transaction.TicketCode,
            "Kho vật tư phụ",
            ct);

        foreach (var item in transaction.Items)
        {
            var projectInventory = await db.ProjectInventories
                .FirstOrDefaultAsync(pi => pi.ProjectCode == projectCode && pi.MaterialCode == item.MaterialCode, ct)
                ?? throw new DomainRuleException(
                    $"Không tìm thấy tồn dự án '{projectCode}' cho vật tư '{item.MaterialCode}'.");
            projectInventory.ReverseActualExport(item.Quantity);
            projectInventory.AddPlannedExport(item.Quantity);
            await AdjustWarehouseQtyAsync(factoryId, item.MaterialCode, -item.Quantity, ct);
        }
    }

    public async Task ApplyCrossProjectTransferAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var fromCode = transaction.ProjectCode;
        var toCode = transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(fromCode) || string.IsNullOrWhiteSpace(toCode))
            throw new DomainRuleException("Phiếu chuyển dự án yêu cầu kho nguồn và kho đích.");
        if (string.Equals(fromCode, toCode, StringComparison.OrdinalIgnoreCase))
            throw new DomainRuleException("Kho nguồn và kho đích phải khác nhau.");

        var materialCodes = transaction.Items
            .Select(i => i.MaterialCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var pricingMap = await GetProjectLatestImportPricingBatchAsync(fromCode, materialCodes, ct);

        var pendingHl = await GetPendingStockDefectQtyByMaterialAsync(fromCode, null, ct);
        foreach (var item in transaction.Items)
        {
            var sourceInventory = await GetOrCreateProjectInventoryAsync(fromCode, item.MaterialCode, ct);
            pendingHl.TryGetValue(item.MaterialCode, out var hold);
            var available = sourceInventory.ActualInventoryQty - hold;
            if (item.Quantity > available)
                throw new DomainRuleException(
                    $"Vật tư {item.MaterialCode} vượt tồn khả dụng tại kho nguồn ({available}).");

            var removePlanned = Math.Min(item.Quantity, sourceInventory.PlannedExportQty);
            if (removePlanned > 0)
                sourceInventory.RemovePlannedExport(removePlanned);

            pricingMap.TryGetValue(item.MaterialCode.Trim(), out var pricing);
            item.UnitPrice = pricing.UnitPrice;
            item.KgPerUnit = pricing.KgPerUnit;

            sourceInventory.ApplyActualExport(item.Quantity);

            var targetInventory = await GetOrCreateProjectInventoryAsync(toCode, item.MaterialCode, ct);
            targetInventory.ApplyActualImport(item.Quantity);
        }
    }

    public async Task ReverseCrossProjectTransferAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var fromCode = transaction.ProjectCode;
        var toCode = transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(fromCode) || string.IsNullOrWhiteSpace(toCode))
            throw new DomainRuleException("Phiếu chuyển dự án yêu cầu kho nguồn và kho đích.");

        await EnsureProjectAvailableForReversalAsync(
            toCode,
            transaction.Items.Select(i => (i.MaterialCode, i.Quantity)),
            transaction.TicketCode,
            ct);

        foreach (var item in transaction.Items)
        {
            var targetInventory = await db.ProjectInventories
                .FirstOrDefaultAsync(pi => pi.ProjectCode == toCode && pi.MaterialCode == item.MaterialCode, ct)
                ?? throw new DomainRuleException(
                    $"Không tìm thấy tồn dự án '{toCode}' cho vật tư '{item.MaterialCode}'.");
            targetInventory.ReverseActualImport(item.Quantity);

            var sourceInventory = await db.ProjectInventories
                .FirstOrDefaultAsync(pi => pi.ProjectCode == fromCode && pi.MaterialCode == item.MaterialCode, ct)
                ?? throw new DomainRuleException(
                    $"Không tìm thấy tồn dự án '{fromCode}' cho vật tư '{item.MaterialCode}'.");
            sourceInventory.ReverseActualExport(item.Quantity);
            sourceInventory.AddPlannedExport(item.Quantity);
        }
    }

    public async Task ApplyStocktakeAdjustmentAsync(
        string projectCode, string materialCode, decimal diffQty, CancellationToken ct = default)
    {
        if (diffQty == 0) return;

        var projectInventory = await GetOrCreateProjectInventoryAsync(projectCode, materialCode, ct);
        if (diffQty > 0)
        {
            projectInventory.ApplyActualImport(diffQty);
            return;
        }

        var exportQty = -diffQty;
        var pending = await GetPendingStockDefectQtyByMaterialAsync(projectCode, null, ct);
        pending.TryGetValue(materialCode, out var hold);
        var available = projectInventory.ActualInventoryQty - projectInventory.PlannedExportQty - hold;
        if (exportQty > available)
            throw new DomainRuleException(
                $"Vật tư {materialCode} không đủ tồn khả dụng để điều chỉnh kiểm kê ({available}).");

        projectInventory.ApplyActualExport(exportQty);
    }

    public async Task CreateProjectExportReturnPlannedAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            throw new DomainRuleException("Phiếu hoàn trả yêu cầu mã kho dự án.");

        foreach (var item in transaction.Items)
        {
            var projectInventory = await GetOrCreateProjectInventoryAsync(
                projectCode, item.MaterialCode, ct);
            projectInventory.AddPlannedImport(item.Quantity);
        }
    }

    public async Task CancelProjectExportReturnPlannedAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            return;

        foreach (var item in transaction.Items)
        {
            var projectInventory = await db.ProjectInventories
                .FirstOrDefaultAsync(
                    pi => pi.ProjectCode == projectCode && pi.MaterialCode == item.MaterialCode, ct);
            projectInventory?.RemovePlannedImport(item.Quantity);
        }
    }

    public async Task ApplyApprovedExportReturnAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            throw new DomainRuleException("Phiếu hoàn trả yêu cầu mã kho dự án.");

        foreach (var item in transaction.Items)
        {
            var projectInventory = await GetOrCreateProjectInventoryAsync(
                projectCode, item.MaterialCode, ct);

            var removePlanned = Math.Min(item.Quantity, projectInventory.PlannedImportQty);
            if (removePlanned > 0)
                projectInventory.RemovePlannedImport(removePlanned);

            projectInventory.ApplyExportReturn(item.Quantity);
        }
    }

    public async Task ReverseApprovedExportReturnAsync(
        WarehouseTransaction transaction, CancellationToken ct = default)
    {
        var projectCode = transaction.ProjectCode ?? transaction.BeneficiaryProjectCode;
        if (string.IsNullOrWhiteSpace(projectCode))
            throw new DomainRuleException("Phiếu hoàn trả yêu cầu mã kho dự án.");

        await EnsureProjectAvailableForReversalAsync(
            projectCode,
            transaction.Items.Select(i => (i.MaterialCode, i.Quantity)),
            transaction.TicketCode,
            ct);

        foreach (var item in transaction.Items)
        {
            var projectInventory = await GetOrCreateProjectInventoryAsync(
                projectCode, item.MaterialCode, ct);
            projectInventory.ApplyActualExport(item.Quantity);
            projectInventory.AddPlannedImport(item.Quantity);
        }
    }

    public async Task EnsureGeneralWarehouseAsync(string? warehouseId = null, CancellationToken ct = default)
    {
        var targetId = !string.IsNullOrWhiteSpace(warehouseId)
            ? warehouseId
            : await GetGeneralWarehouseIdAsync(ct);

        var exists = db.WmsWarehouses.Local.Any(w =>
                !w.IsDeleted && string.Equals(w.Id, targetId, StringComparison.OrdinalIgnoreCase))
            || await db.WmsWarehouses.AnyAsync(w => w.Id == targetId, ct);
        if (exists) return;

        db.WmsWarehouses.Add(new WmsWarehouse
        {
            Id = targetId,
            Code = targetId,
            Name = "Kho tồn",
            Group = "Kho tồn",
            Address = "",
            Branch = "",
            Manager = "",
            Status = "active",
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task EnsureFactoryWarehouseAsync(string? warehouseId = null, CancellationToken ct = default)
    {
        var targetId = !string.IsNullOrWhiteSpace(warehouseId)
            ? warehouseId.Trim()
            : await GetFactoryWarehouseIdAsync(ct);

        var existing = db.WmsWarehouses.Local
                .FirstOrDefault(w => string.Equals(w.Id, targetId, StringComparison.OrdinalIgnoreCase))
            ?? await db.WmsWarehouses
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(w => w.Id == targetId, ct);
        if (existing is not null)
        {
            if (existing.DeletedAt != null)
            {
                existing.DeletedAt = null;
                existing.Status = "active";
                existing.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            return;
        }

        var code = string.Equals(targetId, WmsWarehouseIds.Factory, StringComparison.OrdinalIgnoreCase)
            ? "KHO-NHA-MAY"
            : targetId;

        db.WmsWarehouses.Add(new WmsWarehouse
        {
            Id = targetId,
            Code = code,
            Name = "Kho vật tư phụ",
            Group = "Kho vật tư phụ",
            Address = "",
            Branch = "",
            Manager = "",
            Status = "active",
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<decimal> GetFactoryLatestImportPriceAsync(string materialCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(materialCode))
            return 0m;

        var trimmed = materialCode.Trim();
        var map = await GetFactoryLatestImportPricesBatchAsync([trimmed], ct);
        return map.TryGetValue(trimmed, out var price) ? price : 0m;
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetFactoryLatestImportPricesBatchAsync(
        IEnumerable<string> materialCodes, CancellationToken ct = default)
    {
        var pricing = await GetFactoryLatestImportPricingBatchAsync(materialCodes, ct);
        return pricing.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.UnitPrice * (kv.Value.KgPerUnit is > 0m ? kv.Value.KgPerUnit.Value : 1m),
            StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyDictionary<string, LatestImportPricing>> GetFactoryLatestImportPricingBatchAsync(
        IEnumerable<string> materialCodes, CancellationToken ct = default)
    {
        var codes = NormalizeMaterialCodes(materialCodes);
        if (codes.Count == 0)
            return new Dictionary<string, LatestImportPricing>(StringComparer.OrdinalIgnoreCase);

        var factoryWarehouseId = await GetFactoryWarehouseIdAsync(ct);

        var rows = await db.WarehouseTransactionItems
            .AsNoTracking()
            .Where(i =>
                i.Transaction.TransactionType == TransactionType.Import
                && i.Transaction.ApprovalStatus == ApprovalStatus.Approved
                && !i.Transaction.IsDirectProcurement
                && i.Transaction.WarehouseId == factoryWarehouseId
                && i.UnitPrice > 0
                && i.Quantity > 0
                && codes.Contains(i.MaterialCode))
            .Select(i => new LatestPricingRow(
                i.MaterialCode,
                i.Id,
                i.Transaction.Id,
                i.Transaction.ApprovedAt ?? i.Transaction.CreatedAt,
                i.UnitPrice,
                i.KgPerUnit))
            .ToListAsync(ct);

        return GroupLatestPricing(rows);
    }

    public async Task<IReadOnlyDictionary<string, LatestImportPricing>> GetGeneralLatestImportPricingBatchAsync(
        IEnumerable<string> materialCodes, CancellationToken ct = default)
    {
        var codes = NormalizeMaterialCodes(materialCodes);
        if (codes.Count == 0)
            return new Dictionary<string, LatestImportPricing>(StringComparer.OrdinalIgnoreCase);

        var factoryId = await GetFactoryWarehouseIdAsync(ct);

        var rows = await db.WarehouseTransactionItems
            .AsNoTracking()
            .Where(i =>
                i.Transaction.TransactionType == TransactionType.Import
                && i.Transaction.ApprovalStatus == ApprovalStatus.Approved
                && (i.Transaction.WarehouseId == null || i.Transaction.WarehouseId != factoryId)
                && i.UnitPrice > 0
                && i.Quantity > 0
                && codes.Contains(i.MaterialCode))
            .Select(i => new LatestPricingRow(
                i.MaterialCode,
                i.Id,
                i.Transaction.Id,
                i.Transaction.ApprovedAt ?? i.Transaction.CreatedAt,
                i.UnitPrice,
                i.KgPerUnit))
            .ToListAsync(ct);

        return GroupLatestPricing(rows);
    }

    public async Task<IReadOnlyDictionary<string, LatestImportPricing>> GetProjectLatestImportPricingBatchAsync(
        string sourceProjectCode,
        IEnumerable<string> materialCodes,
        CancellationToken ct = default)
    {
        var codes = NormalizeMaterialCodes(materialCodes);
        if (codes.Count == 0)
            return new Dictionary<string, LatestImportPricing>(StringComparer.OrdinalIgnoreCase);

        var trimmedProject = sourceProjectCode?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedProject))
            return await GetGeneralLatestImportPricingBatchAsync(codes, ct);

        var projectRows = await db.WarehouseTransactionItems
            .AsNoTracking()
            .Where(i =>
                i.Transaction.ApprovalStatus == ApprovalStatus.Approved
                && i.UnitPrice > 0
                && i.Quantity > 0
                && codes.Contains(i.MaterialCode)
                && (
                    (i.Transaction.TransactionType == TransactionType.Import
                     && !i.Transaction.IsDirectProcurement
                     && (i.Transaction.ProjectCode == trimmedProject || i.Transaction.BeneficiaryProjectCode == trimmedProject))
                    || (i.Transaction.TransactionType == TransactionType.Transfer
                        && !i.Transaction.IsFactoryDirectIssue
                        && (i.Transaction.BeneficiaryProjectCode == trimmedProject || i.Transaction.ToWarehouseId == trimmedProject))
                    || (i.Transaction.TransactionType == TransactionType.ExportReturn
                        && (i.Transaction.ProjectCode == trimmedProject || i.Transaction.BeneficiaryProjectCode == trimmedProject))
                ))
            .Select(i => new LatestPricingRow(
                i.MaterialCode,
                i.Id,
                i.Transaction.Id,
                i.Transaction.ApprovedAt ?? i.Transaction.CreatedAt,
                i.UnitPrice,
                i.KgPerUnit))
            .ToListAsync(ct);

        var result = GroupLatestPricing(projectRows);
        var missingCodes = codes.Where(c => !result.ContainsKey(c)).ToList();
        if (missingCodes.Count > 0)
        {
            var fallback = await GetGeneralLatestImportPricingBatchAsync(missingCodes, ct);
            foreach (var kv in fallback)
                result[kv.Key] = kv.Value;
        }

        return result;
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetGeneralTransferUnitPricesBatchAsync(
        IEnumerable<string> materialCodes, CancellationToken ct = default)
    {
        var pricing = await GetGeneralLatestImportPricingBatchAsync(materialCodes, ct);
        return pricing.ToDictionary(
            kv => kv.Key,
            kv => Math.Round(
                kv.Value.UnitPrice * (kv.Value.KgPerUnit is > 0m ? kv.Value.KgPerUnit.Value : 1m),
                2,
                MidpointRounding.AwayFromZero),
            StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> NormalizeMaterialCodes(IEnumerable<string> materialCodes) =>
        materialCodes
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static Dictionary<string, LatestImportPricing> GroupLatestPricing(IEnumerable<LatestPricingRow> rows)
    {
        var result = new Dictionary<string, LatestImportPricing>(StringComparer.OrdinalIgnoreCase);
        foreach (var byMaterial in rows.GroupBy(r => r.MaterialCode.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var latest = byMaterial
                .OrderByDescending(x => x.EffectiveAt)
                .ThenByDescending(x => x.TransactionId)
                .ThenByDescending(x => x.LineId)
                .First();

            result[byMaterial.Key] = new LatestImportPricing(
                latest.UnitPrice,
                latest.KgPerUnit is > 0m ? latest.KgPerUnit : null);
        }
        return result;
    }

    private sealed record LatestPricingRow(
        string MaterialCode,
        int LineId,
        Guid TransactionId,
        DateTime EffectiveAt,
        decimal UnitPrice,
        decimal? KgPerUnit);

    public async Task ApplyProjectCloseTransferAsync(string projectCode, CancellationToken ct = default)
    {
        var generalWarehouseId = await GetGeneralWarehouseIdAsync(ct);
        await EnsureGeneralWarehouseAsync(generalWarehouseId, ct);
        var inventories = await db.ProjectInventories
            .Where(pi => pi.ProjectCode == projectCode)
            .ToListAsync(ct);

        foreach (var row in inventories)
        {
            var remaining = row.ActualInventoryQty;
            if (remaining <= 0)
                continue;

            await AdjustWarehouseQtyAsync(generalWarehouseId, row.MaterialCode, remaining, ct);
            row.ApplyActualExport(remaining);
        }

        await CancelReservationsForProjectAsync(projectCode, ct);
    }

    private async Task CancelReservationsForProjectAsync(string projectCode, CancellationToken ct)
    {
        var ticketCodes = await db.InventoryReservations
            .Where(r => r.ProjectCode == projectCode && r.Status == ReservationStatus.Holding)
            .Select(r => r.SourceTicketCode)
            .Distinct()
            .ToListAsync(ct);

        foreach (var ticketCode in ticketCodes)
            await CancelReservationsAsync(ticketCode, ct);
    }

    private async Task<ProjectInventory> GetOrCreateProjectInventoryAsync(
        string projectCode, string materialCode, CancellationToken ct)
    {
        var inventory = db.ProjectInventories.Local.FirstOrDefault(pi =>
                !pi.IsDeleted
                && string.Equals(pi.ProjectCode, projectCode, StringComparison.OrdinalIgnoreCase)
                && string.Equals(pi.MaterialCode, materialCode, StringComparison.OrdinalIgnoreCase))
            ?? await db.ProjectInventories
                .FirstOrDefaultAsync(pi => pi.ProjectCode == projectCode && pi.MaterialCode == materialCode, ct);

        if (inventory is not null)
            return inventory;

        inventory = new ProjectInventory
        {
            ProjectCode = projectCode,
            MaterialCode = materialCode
        };
        db.ProjectInventories.Add(inventory);
        return inventory;
    }

    private async Task DeductSourceWarehouseAsync(WarehouseTransaction transaction, CancellationToken ct)
    {
        var warehouseId = transaction.WarehouseId ?? "";
        foreach (var item in transaction.Items)
        {
            if (item.Quantity <= 0)
                continue;

            var available = await GetAvailableQtyAsync(warehouseId, item.MaterialCode, ct);
            if (item.Quantity > available)
                throw new DomainRuleException(
                    $"Kho tồn không đủ '{item.MaterialCode}' (khả dụng {available:0.##}, cần {item.Quantity:0.##}).");

            await AdjustWarehouseQtyAsync(warehouseId, item.MaterialCode, -item.Quantity, ct);
        }
    }

    public async Task<bool> IsCompanyWarehouseIdAsync(string? warehouseId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(warehouseId))
            return false;

        var trimmed = warehouseId.Trim();
        if (string.Equals(trimmed, WmsWarehouseIds.General, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, WmsWarehouseIds.Factory, StringComparison.OrdinalIgnoreCase))
            return true;

        var generalId = await GetGeneralWarehouseIdAsync(ct);
        var factoryId = await GetFactoryWarehouseIdAsync(ct);
        return string.Equals(trimmed, generalId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, factoryId, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<decimal> ComputeProjectFifoUnitPriceAsync(
        string projectCode,
        string materialCode,
        decimal quantity,
        decimal? exportKgPerUnit = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(projectCode)
            || string.IsNullOrWhiteSpace(materialCode)
            || quantity <= 0m)
            return 0m;

        var trimmedProject = projectCode.Trim();
        var trimmedMaterial = materialCode.Trim();

        var incomingLots = await db.WarehouseTransactionItems
            .AsNoTracking()
            .Where(i =>
                i.MaterialCode == trimmedMaterial
                && i.Quantity > 0
                && i.Transaction.ApprovalStatus == ApprovalStatus.Approved
                && (
                    (i.Transaction.TransactionType == TransactionType.Import
                     && !i.Transaction.IsDirectProcurement
                     && (i.Transaction.ProjectCode == trimmedProject || i.Transaction.BeneficiaryProjectCode == trimmedProject))
                    || (i.Transaction.TransactionType == TransactionType.Transfer
                        && !i.Transaction.IsFactoryDirectIssue
                        && (i.Transaction.ToWarehouseId == trimmedProject || i.Transaction.BeneficiaryProjectCode == trimmedProject))
                    || (i.Transaction.TransactionType == TransactionType.ExportReturn
                        && i.Transaction.ProjectCode == trimmedProject)
                ))
            .Select(i => new
            {
                EffectiveAt = i.Transaction.ApprovedAt ?? i.Transaction.CreatedAt,
                TxId = i.Transaction.Id,
                ItemId = i.Id,
                i.Quantity,
                i.UnitPrice,
                i.KgPerUnit,
            })
            .OrderBy(x => x.EffectiveAt)
            .ThenBy(x => x.TxId)
            .ThenBy(x => x.ItemId)
            .ToListAsync(ct);

        if (incomingLots.Count == 0)
            return 0m;

        var alreadyConsumedQty = await db.WarehouseTransactionItems
            .AsNoTracking()
            .Where(i =>
                i.MaterialCode == trimmedMaterial
                && i.Quantity > 0
                && i.Transaction.ApprovalStatus == ApprovalStatus.Approved
                && (
                    (i.Transaction.TransactionType == TransactionType.Export
                     && !i.Transaction.IsDirectProcurement
                     && !i.Transaction.IsFactoryDirectIssue
                     && i.Transaction.ProjectCode == trimmedProject)
                    || (i.Transaction.TransactionType == TransactionType.Transfer
                        && i.Transaction.FromWarehouseId == trimmedProject)
                ))
            .SumAsync(i => (decimal?)i.Quantity, ct) ?? 0m;

        var skipRemaining = alreadyConsumedQty;
        var need = quantity;
        var consumedQty = 0m;
        var consumedCost = 0m;

        foreach (var lot in incomingLots)
        {
            if (skipRemaining >= lot.Quantity)
            {
                skipRemaining -= lot.Quantity;
                continue;
            }

            var availableInLot = lot.Quantity - skipRemaining;
            skipRemaining = 0m;

            var take = Math.Min(availableInLot, need);
            var effectiveUnitPrice = (lot.KgPerUnit is > 0m ? lot.KgPerUnit.Value : 1m) * lot.UnitPrice;
            consumedQty += take;
            consumedCost += take * effectiveUnitPrice;
            need -= take;

            if (need <= 0m)
                break;
        }

        if (consumedQty <= 0m || consumedCost <= 0m)
            return 0m;

        var denom = consumedQty * (exportKgPerUnit is > 0m ? exportKgPerUnit.Value : 1m);
        return Math.Round(consumedCost / denom, 2, MidpointRounding.AwayFromZero);
    }

    public async Task AdjustWarehouseQtyAsync(
        string warehouseId, string materialCode, decimal delta, CancellationToken ct = default)
    {
        var inventory = db.WarehouseInventories.Local.FirstOrDefault(i =>
                !i.IsDeleted
                && string.Equals(i.WarehouseId, warehouseId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(i.MaterialCode, materialCode, StringComparison.OrdinalIgnoreCase))
            ?? await db.WarehouseInventories
                .FirstOrDefaultAsync(i => i.WarehouseId == warehouseId && i.MaterialCode == materialCode, ct);

        if (inventory is null)
        {
            inventory = new WarehouseInventory
            {
                WarehouseId = warehouseId,
                MaterialCode = materialCode,
                Qty = 0
            };
            db.WarehouseInventories.Add(inventory);
        }

        inventory.Qty += delta;
        inventory.UpdatedAt = DateTime.UtcNow;
    }

    private async Task ReverseDirectIssueAsync(
        WarehouseTransaction importTransaction, CancellationToken ct)
    {
        var projectCode = importTransaction.BeneficiaryProjectCode
            ?? importTransaction.ProjectCode
            ?? throw new DomainRuleException("Direct Issue yêu cầu mã dự án thụ hưởng.");

        var linkedExport = await FindLinkedDirectExportAsync(importTransaction, ct);
        if (linkedExport is not null)
        {
            linkedExport.ApprovalStatus = ApprovalStatus.Pending;
            linkedExport.WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Pending;
            linkedExport.ApprovedById = null;
            linkedExport.ApprovedByName = null;
            linkedExport.ApprovedAt = null;
            linkedExport.UpdatedAt = DateTime.UtcNow;
        }

        foreach (var item in importTransaction.Items)
        {
            var projectInventory = await db.ProjectInventories
                .FirstOrDefaultAsync(pi => pi.ProjectCode == projectCode && pi.MaterialCode == item.MaterialCode, ct)
                ?? throw new DomainRuleException(
                    $"Không tìm thấy tồn dự án '{projectCode}' cho vật tư '{item.MaterialCode}'.");
            projectInventory.ReverseActualImport(item.Quantity);
            projectInventory.ReverseActualExport(item.Quantity);
        }
    }

    private async Task ReverseFulfilledReservationsAsync(
        string ticketCode,
        List<InventoryReservation> reservations,
        CancellationToken ct)
    {
        foreach (var group in reservations.GroupBy(r => r.ProjectCode, StringComparer.OrdinalIgnoreCase))
        {
            await EnsureProjectAvailableForReversalAsync(
                group.Key,
                group.Select(r => (r.MaterialCode, r.ReservedQty + r.ExternalQty)),
                ticketCode,
                ct);
        }

        foreach (var reservation in reservations)
        {
            var fulfilledTotal = reservation.ReservedQty + reservation.ExternalQty;
            reservation.Status = ReservationStatus.Holding;
            reservation.FulfilledQty = 0m;
            reservation.FulfilledAt = null;
            reservation.UpdatedAt = DateTime.UtcNow;

            if (reservation.ReservedQty > 0)
                await AdjustWarehouseQtyAsync(
                    reservation.WarehouseId, reservation.MaterialCode, reservation.ReservedQty, ct);

            var projectInventory = await GetOrCreateProjectInventoryAsync(
                reservation.ProjectCode, reservation.MaterialCode, ct);
            projectInventory.ReverseActualImport(fulfilledTotal);
            projectInventory.AddPlannedImport(fulfilledTotal);
            if (reservation.ReservedQty > 0)
                projectInventory.AddReserved(reservation.ReservedQty);
        }
    }

    private async Task EnsureProjectAvailableForReversalAsync(
        string projectCode,
        IEnumerable<(string MaterialCode, decimal Qty)> items,
        string ticketCode,
        CancellationToken ct)
    {
        var cumulative = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var (materialCode, qty) in items)
        {
            if (qty <= 0) continue;
            var already = cumulative.GetValueOrDefault(materialCode);
            var available = await GetProjectAvailableQtyAsync(projectCode, materialCode, excludeStockDefectTicketCode: null, ct) - already;
            if (qty > available)
                throw new DomainRuleException(
                    $"Không thể hủy duyệt phiếu '{ticketCode}': vật tư '{materialCode}' tại kho dự án '{projectCode}' chỉ còn {available:0.##} khả dụng (cần hoàn trả {qty:0.##}).");
            cumulative[materialCode] = already + qty;
        }
    }

    private async Task EnsureWarehouseAvailableForReversalAsync(
        string warehouseId,
        IEnumerable<(string MaterialCode, decimal Qty)> items,
        string ticketCode,
        string warehouseLabel,
        CancellationToken ct)
    {
        var cumulative = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var (materialCode, qty) in items)
        {
            if (qty <= 0) continue;
            var already = cumulative.GetValueOrDefault(materialCode);
            var available = await GetAvailableQtyAsync(warehouseId, materialCode, ct) - already;
            if (qty > available)
                throw new DomainRuleException(
                    $"Không thể hủy duyệt phiếu '{ticketCode}': vật tư '{materialCode}' tại {warehouseLabel} chỉ còn {available:0.##} khả dụng (cần hoàn trả {qty:0.##}).");
            cumulative[materialCode] = already + qty;
        }
    }
}
