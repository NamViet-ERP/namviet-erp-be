using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public interface ISupplierPriceBookService
{
    Task<SupplierPriceBookListResponseDto> ListAsync(
        int? supplierId,
        int? categoryId,
        string? search,
        string? status,
        bool includeHistory,
        CancellationToken ct = default);

    Task<IReadOnlyList<SupplierPriceEntryDto>> HistoryAsync(
        int? supplierId,
        string materialCode,
        CancellationToken ct = default);

    Task<IReadOnlyList<SupplierPriceEntryDto>> SuggestAsync(
        string materialCode,
        int? supplierId,
        DateOnly? asOfDate,
        CancellationToken ct = default);

    Task<LatestPurchaseSuggestionDto> GetLatestPurchaseAsync(
        string materialCode,
        int? supplierId,
        CancellationToken ct = default);

    Task<SupplierPriceEntryDto> CreateAsync(
        CreateSupplierPriceEntryRequest request,
        CancellationToken ct = default);

    Task<SupplierPriceEntryDto> UpdateAsync(
        Guid id,
        UpdateSupplierPriceEntryRequest request,
        CancellationToken ct = default);

    Task<SupplierPriceEntryDto> DeactivateAsync(
        Guid id,
        CancellationToken ct = default);

    Task<SupplierPriceEntryDto> ApproveAsync(
        Guid id,
        CancellationToken ct = default);

    Task<SupplierPriceEntryDto> RejectAsync(
        Guid id,
        RejectSupplierPriceEntryRequest request,
        CancellationToken ct = default);

    Task DeleteAsync(
        Guid id,
        CancellationToken ct = default);

    Task<byte[]> ExportExcelAsync(
        int? supplierId,
        int? categoryId,
        string? search,
        string? status,
        bool includeHistory,
        CancellationToken ct = default);

    Task<SupplierPriceBookSettingsDto> GetSettingsAsync(CancellationToken ct = default);

    Task<SupplierPriceBookSettingsDto> UpdateSettingsAsync(
        UpdateSupplierPriceBookSettingsRequest request,
        CancellationToken ct = default);

    byte[] BuildImportTemplate();

    Task<SupplierPriceImportPreviewResponseDto> PreviewImportAsync(
        Stream stream,
        CancellationToken ct = default);

    Task<SupplierPriceImportCommitResultDto> CommitImportAsync(
        SupplierPriceImportCommitRequest request,
        CancellationToken ct = default);
}

public sealed class SupplierPriceBookService(
    WarehouseDbContext db,
    ICurrentUser currentUser,
    IMaterialSortOrderService? materialSortOrder = null) : ISupplierPriceBookService
{
    private IMaterialSortOrderService SortOrderService =>
        materialSortOrder ?? new MaterialSortOrderService(db, currentUser);
    public static readonly SupplierPriceBookSettingsDto DefaultSettings = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string ApprovePermission = "purchasing.supplier_price_book.approve";

    public async Task<SupplierPriceBookListResponseDto> ListAsync(
        int? supplierId,
        int? categoryId,
        string? search,
        string? status,
        bool includeHistory,
        CancellationToken ct = default)
    {
        var query = db.SupplierPriceEntries.AsNoTracking().AsQueryable();

        if (supplierId is > 0)
            query = query.Where(x => x.SupplierId == supplierId.Value);

        if (categoryId is > 0)
        {
            var catIds = await DescendantCategoryIdsAsync(categoryId.Value, ct);
            var matCodes = await db.Materials.AsNoTracking()
                .Where(m => catIds.Contains(m.CategoryId))
                .Select(m => m.MaterialCode)
                .ToListAsync(ct);
            query = query.Where(x => matCodes.Contains(x.MaterialCode));
        }

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        var rows = (await query.ToListAsync(ct))
            .OrderBy(x => x.MaterialCode, Comparer<string?>.Create((a, b) => sortPlan.CompareCodes(a, b)))
            .ThenBy(x => x.SupplierName)
            .ThenByDescending(x => x.ValidFrom)
            .ThenByDescending(x => x.CreatedAt)
            .ToList();

        var q = VietnameseTextSearch.Fold(search);
        if (q.Length > 0)
        {
            rows = rows.Where(x =>
                VietnameseTextSearch.Fold(x.MaterialCode).Contains(q, StringComparison.Ordinal)
                || VietnameseTextSearch.Fold(x.MaterialName).Contains(q, StringComparison.Ordinal)
                || (x.SupplierName is not null && VietnameseTextSearch.Fold(x.SupplierName).Contains(q, StringComparison.Ordinal)))
                .ToList();
        }

        var summary = new SupplierPriceBookSummaryDto(
            Total: rows.Count,
            Active: rows.Count(x => x.Status == SupplierPriceStatuses.Active),
            Pending: rows.Count(x => x.Status == SupplierPriceStatuses.Pending),
            Rejected: rows.Count(x => x.Status == SupplierPriceStatuses.Rejected),
            Superseded: rows.Count(x => x.Status == SupplierPriceStatuses.Superseded),
            Expired: rows.Count(x => x.Status == SupplierPriceStatuses.Expired));

        IEnumerable<SupplierPriceEntry> filtered = rows;
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalizedStatus = status.Trim();
            filtered = filtered.Where(x => string.Equals(x.Status, normalizedStatus, StringComparison.OrdinalIgnoreCase));
        }
        else if (!includeHistory)
        {
            filtered = filtered.Where(x =>
                x.Status == SupplierPriceStatuses.Active
                || x.Status == SupplierPriceStatuses.Pending);
        }

        return new SupplierPriceBookListResponseDto(
            filtered.Select(ToDto).ToList(),
            summary);
    }

    public async Task<IReadOnlyList<SupplierPriceEntryDto>> HistoryAsync(
        int? supplierId,
        string materialCode,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(materialCode))
            throw new DomainRuleException("Mã vật tư không được để trống.");

        var code = materialCode.Trim();
        var query = db.SupplierPriceEntries.AsNoTracking()
            .Where(x => x.MaterialCode == code);

        if (supplierId is > 0)
            query = query.Where(x => x.SupplierId == supplierId.Value);

        var rows = await query
            .OrderByDescending(x => x.ValidFrom)
            .ThenByDescending(x => x.CreatedAt)
            .ToListAsync(ct);

        return rows.Select(ToDto).ToList();
    }

    public async Task<IReadOnlyList<SupplierPriceEntryDto>> SuggestAsync(
        string materialCode,
        int? supplierId,
        DateOnly? asOfDate,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(materialCode))
            throw new DomainRuleException("Mã vật tư không được để trống.");

        var code = materialCode.Trim();
        var asOf = asOfDate ?? DateOnly.FromDateTime(DateTime.UtcNow);

        var query = db.SupplierPriceEntries.AsNoTracking()
            .Where(x => x.MaterialCode == code
                        && x.Status == SupplierPriceStatuses.Active
                        && x.ValidFrom <= asOf
                        && (x.ValidTo == null || x.ValidTo >= asOf));

        if (supplierId is > 0)
            query = query.Where(x => x.SupplierId == supplierId.Value);

        var rows = await query
            .OrderBy(x => x.UnitPrice)
            .ThenByDescending(x => x.ValidFrom)
            .ToListAsync(ct);

        return rows.Select(ToDto).ToList();
    }

    public async Task<LatestPurchaseSuggestionDto> GetLatestPurchaseAsync(
        string materialCode,
        int? supplierId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(materialCode))
            throw new DomainRuleException("Mã vật tư không được để trống.");

        var code = materialCode.Trim();

        var poQuery =
            from item in db.PurchaseOrderItems.AsNoTracking()
            join po in db.PurchaseOrders.AsNoTracking() on item.PoCode equals po.Code
            where item.MaterialCode == code && item.PoPrice > 0
            select new { item, po };

        if (supplierId is > 0)
            poQuery = poQuery.Where(x => x.po.SupplierId == supplierId.Value);

        var latestPo = await poQuery
            .OrderByDescending(x => x.po.OrderDate)
            .ThenByDescending(x => x.po.CreatedAt)
            .Select(x => new
            {
                UnitPrice = x.item.PoPrice,
                x.po.SupplierId,
                SupplierName = x.po.SupplierNameSnapshot,
                x.item.Unit,
                x.item.KgPerUnit,
                PurchaseDate = x.po.OrderDate,
                ReferenceCode = x.po.Code,
            })
            .FirstOrDefaultAsync(ct);

        var livePlanStatuses = new[]
        {
            PurchasePlanStatuses.Approved,
            PurchasePlanStatuses.Closed,
            PurchasePlanStatuses.ActiveLegacy,
        };

        string? filterSupplierName = null;
        var filterBySupplier = supplierId is > 0;
        if (filterBySupplier)
        {
            filterSupplierName = await db.Suppliers.AsNoTracking()
                .Where(s => s.Id == supplierId!.Value)
                .Select(s => s.SupplierName)
                .FirstOrDefaultAsync(ct);
        }

        var planRows = await (
            from line in db.PurchasePlanLines.AsNoTracking()
            join plan in db.PurchasePlans.AsNoTracking() on line.PlanCode equals plan.Code
            where line.MaterialCode == code
                  && line.PurchaseUnitPrice > 0
                  && livePlanStatuses.Contains(plan.Status)
            select new
            {
                UnitPrice = line.PurchaseUnitPrice!.Value,
                line.Unit,
                KgPerUnit = line.PurchaseKgPerUnit ?? line.SelectedKgPerUnit ?? line.KgPerUnit,
                PurchaseDate = line.OrderedDate ?? line.ActualReceiptDate,
                line.PurchaseSupplierName,
                line.SelectedSupplierName,
                ReferenceCode = line.PlanCode,
                plan.UpdatedAt,
                line.Id,
            }
        ).ToListAsync(ct);

        var filteredPlans = planRows.Select(r =>
        {
            var rawSupplier = r.PurchaseSupplierName ?? r.SelectedSupplierName;
            var supplierName = string.IsNullOrWhiteSpace(rawSupplier) ? null : rawSupplier.Trim();
            return new
            {
                r.UnitPrice,
                r.Unit,
                r.KgPerUnit,
                r.PurchaseDate,
                SupplierName = supplierName,
                r.ReferenceCode,
                r.UpdatedAt,
                r.Id,
            };
        });

        if (filterBySupplier)
        {
            filteredPlans = string.IsNullOrWhiteSpace(filterSupplierName)
                ? []
                : filteredPlans.Where(r =>
                    string.Equals(r.SupplierName, filterSupplierName.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        var latestPlan = filteredPlans
            .OrderByDescending(r => r.PurchaseDate ?? DateOnly.MinValue)
            .ThenByDescending(r => r.UpdatedAt)
            .ThenByDescending(r => r.Id)
            .FirstOrDefault();

        if (latestPo is null && latestPlan is null)
            return new LatestPurchaseSuggestionDto(false, null, null, null, null, null, null, null, null);

        var usePo = latestPo is not null && (
            latestPlan is null
            || latestPo.PurchaseDate >= (latestPlan.PurchaseDate ?? DateOnly.MinValue));

        if (usePo && latestPo is not null)
        {
            return new LatestPurchaseSuggestionDto(
                Found: true,
                UnitPrice: latestPo.UnitPrice,
                SupplierId: latestPo.SupplierId,
                SupplierName: latestPo.SupplierName,
                Unit: latestPo.Unit,
                KgPerUnit: latestPo.KgPerUnit,
                PurchaseDate: latestPo.PurchaseDate,
                ReferenceCode: latestPo.ReferenceCode,
                SourceKind: "po");
        }

        int? resolvedSupplierId = filterBySupplier ? supplierId : null;
        if (resolvedSupplierId is null && !string.IsNullOrWhiteSpace(latestPlan!.SupplierName))
        {
            var targetName = latestPlan.SupplierName;
            resolvedSupplierId = await db.Suppliers.AsNoTracking()
                .Where(s => s.SupplierName.ToLower() == targetName.ToLower())
                .Select(s => (int?)s.Id)
                .FirstOrDefaultAsync(ct);
        }

        return new LatestPurchaseSuggestionDto(
            Found: true,
            UnitPrice: latestPlan!.UnitPrice,
            SupplierId: resolvedSupplierId,
            SupplierName: latestPlan.SupplierName,
            Unit: latestPlan.Unit,
            KgPerUnit: latestPlan.KgPerUnit,
            PurchaseDate: latestPlan.PurchaseDate,
            ReferenceCode: latestPlan.ReferenceCode,
            SourceKind: "plan");
    }

    public async Task<SupplierPriceEntryDto> CreateAsync(
        CreateSupplierPriceEntryRequest request,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.MaterialCode))
            throw new DomainRuleException("Mã vật tư không được để trống.");

        if (request.UnitPrice <= 0)
            throw new DomainRuleException("Đơn giá phải lớn hơn 0.");

        var code = request.MaterialCode.Trim();
        var material = await db.Materials.AsNoTracking()
            .FirstOrDefaultAsync(m => m.MaterialCode == code, ct)
            ?? throw new DomainRuleException($"Không tìm thấy vật tư '{code}'.");

        Supplier? supplier = null;
        if (request.SupplierId is > 0)
        {
            supplier = await db.Suppliers.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == request.SupplierId.Value, ct)
                ?? throw new DomainRuleException($"Không tìm thấy nhà cung cấp id={request.SupplierId.Value}.");
        }

        var unit = string.IsNullOrWhiteSpace(request.Unit) ? material.Unit : request.Unit.Trim();
        var validFrom = request.ValidFrom ?? DateOnly.FromDateTime(DateTime.UtcNow);
        if (request.ValidTo is not null && request.ValidTo < validFrom)
            throw new DomainRuleException("Ngày hết hiệu lực phải lớn hơn hoặc bằng ngày bắt đầu hiệu lực.");

        var currency = string.IsNullOrWhiteSpace(request.Currency) ? "VND" : request.Currency.Trim().ToUpperInvariant();
        if (currency.Length > 10)
            throw new DomainRuleException("Mã tiền tệ tối đa 10 ký tự.");

        var source = NormalizeSource(request.Source);
        var settings = await GetSettingsAsync(ct);

        await EnsurePriceDeviationValidAsync(
            supplier?.Id,
            material.MaterialCode,
            unit,
            request.UnitPrice,
            request.PriceDeviationReason,
            settings,
            ct);

        var now = DateTime.UtcNow;
        var actorName = ResolveActorName();
        var entry = new SupplierPriceEntry
        {
            Id = Guid.NewGuid(),
            MaterialCode = material.MaterialCode,
            MaterialName = material.MaterialName,
            SupplierId = supplier?.Id,
            SupplierName = supplier?.SupplierName,
            Unit = unit,
            KgPerUnit = request.KgPerUnit,
            UnitPrice = request.UnitPrice,
            Currency = currency,
            VatIncluded = request.VatIncluded,
            VatRate = request.VatRate,
            MinQty = request.MinQty,
            LeadTimeDays = request.LeadTimeDays,
            ValidFrom = validFrom,
            ValidTo = request.ValidTo,
            Status = SupplierPriceStatuses.Pending,
            Source = source,
            Note = TrimOrNull(request.Note, 2000),
            PriceDeviationReason = TrimOrNull(request.PriceDeviationReason, 500),
            ImageUrl = TrimOrNull(request.ImageUrl, 500),
            CreatedById = currentUser.Id,
            CreatedByName = actorName,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var canAutoApprove = request.AutoApprove && currentUser.HasPermission(ApprovePermission);
        if (!canAutoApprove)
        {
            db.SupplierPriceEntries.Add(entry);
            await db.SaveChangesAsync(ct);
            return ToDto(entry);
        }

        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        await SupersedeActiveEntriesAsync(entry, now, actorName, ct);
        db.SupplierPriceEntries.Add(entry);
        await db.SaveChangesAsync(ct);

        if (tx is not null)
            await tx.CommitAsync(ct);

        return ToDto(entry);
    }

    public async Task<SupplierPriceEntryDto> UpdateAsync(
        Guid id,
        UpdateSupplierPriceEntryRequest request,
        CancellationToken ct = default)
    {
        var entry = await db.SupplierPriceEntries.FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy bảng giá id={id}.");

        var now = DateTime.UtcNow;

        if (entry.Status == SupplierPriceStatuses.Pending)
        {
            if (request.UnitPrice <= 0)
                throw new DomainRuleException("Đơn giá phải lớn hơn 0.");

            if (request.ValidTo is not null && request.ValidTo < request.ValidFrom)
                throw new DomainRuleException("Ngày hết hiệu lực phải lớn hơn hoặc bằng ngày bắt đầu hiệu lực.");

            Supplier? supplier = null;
            if (request.SupplierId is > 0)
            {
                supplier = await db.Suppliers.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.Id == request.SupplierId.Value, ct)
                    ?? throw new DomainRuleException($"Không tìm thấy nhà cung cấp id={request.SupplierId.Value}.");
            }

            var unit = string.IsNullOrWhiteSpace(request.Unit) ? entry.Unit : request.Unit.Trim();
            var currency = string.IsNullOrWhiteSpace(request.Currency) ? "VND" : request.Currency.Trim().ToUpperInvariant();
            if (currency.Length > 10)
                throw new DomainRuleException("Mã tiền tệ tối đa 10 ký tự.");

            var settings = await GetSettingsAsync(ct);
            await EnsurePriceDeviationValidAsync(
                supplier?.Id,
                entry.MaterialCode,
                unit,
                request.UnitPrice,
                request.PriceDeviationReason,
                settings,
                ct);

            entry.SupplierId = supplier?.Id;
            entry.SupplierName = supplier?.SupplierName;
            entry.Unit = unit;
            entry.KgPerUnit = request.KgPerUnit;
            entry.UnitPrice = request.UnitPrice;
            entry.Currency = currency;
            entry.MinQty = request.MinQty;
            entry.LeadTimeDays = request.LeadTimeDays;
            entry.ValidFrom = request.ValidFrom;
            entry.ValidTo = request.ValidTo;
            entry.Note = TrimOrNull(request.Note, 2000);
            entry.PriceDeviationReason = TrimOrNull(request.PriceDeviationReason, 500);
            entry.ImageUrl = TrimOrNull(request.ImageUrl, 500);
            entry.UpdatedAt = now;
        }
        else if (entry.Status == SupplierPriceStatuses.Active)
        {
            if (request.UnitPrice != entry.UnitPrice
                || request.SupplierId != entry.SupplierId
                || request.ValidFrom != entry.ValidFrom)
            {
                throw new DomainRuleException(
                    "Dòng giá đang Hiệu lực chỉ cho phép gia hạn ngày hết hiệu lực, ảnh báo giá và ghi chú; không được sửa đơn giá, nhà cung cấp hoặc ngày bắt đầu.");
            }

            if (request.ValidTo is not null && request.ValidTo < entry.ValidFrom)
                throw new DomainRuleException("Ngày hết hiệu lực phải lớn hơn hoặc bằng ngày bắt đầu hiệu lực.");

            entry.ValidTo = request.ValidTo;
            entry.MinQty = request.MinQty;
            entry.LeadTimeDays = request.LeadTimeDays;
            entry.Note = TrimOrNull(request.Note, 2000);
            entry.ImageUrl = TrimOrNull(request.ImageUrl, 500);
            entry.UpdatedAt = now;
        }
        else
        {
            throw new PurchasingConflictException("Chỉ có thể sửa dòng Chờ duyệt hoặc gia hạn/ghi chú dòng Hiệu lực.");
        }

        await db.SaveChangesAsync(ct);
        return ToDto(entry);
    }

    public async Task<SupplierPriceEntryDto> DeactivateAsync(Guid id, CancellationToken ct = default)
    {
        var entry = await db.SupplierPriceEntries.FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy bảng giá id={id}.");

        if (entry.Status != SupplierPriceStatuses.Active)
            throw new PurchasingConflictException("Chỉ có thể ngừng hiệu lực bản ghi đang ở trạng thái Hiệu lực.");

        var now = DateTime.UtcNow;
        entry.Status = SupplierPriceStatuses.Expired;
        entry.ValidTo ??= DateOnly.FromDateTime(now);
        entry.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        return ToDto(entry);
    }

    public async Task<SupplierPriceEntryDto> ApproveAsync(Guid id, CancellationToken ct = default)
    {
        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        var entry = await db.SupplierPriceEntries.FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy bảng giá id={id}.");

        if (entry.Status != SupplierPriceStatuses.Pending)
            throw new PurchasingConflictException("Chỉ có thể duyệt bản ghi đang ở trạng thái Chờ duyệt.");

        var now = DateTime.UtcNow;
        var actorName = ResolveActorName();

        await SupersedeActiveEntriesAsync(entry, now, actorName, ct);
        await db.SaveChangesAsync(ct);

        if (tx is not null)
            await tx.CommitAsync(ct);

        return ToDto(entry);
    }

    public async Task<SupplierPriceEntryDto> RejectAsync(
        Guid id,
        RejectSupplierPriceEntryRequest request,
        CancellationToken ct = default)
    {
        var entry = await db.SupplierPriceEntries.FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy bảng giá id={id}.");

        if (entry.Status != SupplierPriceStatuses.Pending)
            throw new PurchasingConflictException("Chỉ có thể từ chối bản ghi đang ở trạng thái Chờ duyệt.");

        if (string.IsNullOrWhiteSpace(request.RejectReason))
            throw new DomainRuleException("Vui lòng nhập lý do từ chối.");

        var now = DateTime.UtcNow;
        entry.Status = SupplierPriceStatuses.Rejected;
        entry.RejectReason = TrimOrNull(request.RejectReason, 500);
        entry.ApprovedById = currentUser.Id;
        entry.ApprovedByName = ResolveActorName();
        entry.ApprovedAt = now;
        entry.UpdatedAt = now;

        await db.SaveChangesAsync(ct);
        return ToDto(entry);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        var entry = await db.SupplierPriceEntries.FirstOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new KeyNotFoundException($"Không tìm thấy bảng giá id={id}.");

        if (entry.Status != SupplierPriceStatuses.Pending && entry.Status != SupplierPriceStatuses.Rejected)
            throw new DomainRuleException("Chỉ được xóa bản ghi ở trạng thái Chờ duyệt hoặc Đã từ chối.");

        var now = DateTime.UtcNow;
        entry.DeletedAt = now;
        entry.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    public async Task<byte[]> ExportExcelAsync(
        int? supplierId,
        int? categoryId,
        string? search,
        string? status,
        bool includeHistory,
        CancellationToken ct = default)
    {
        var list = await ListAsync(supplierId, categoryId, search, status, includeHistory, ct);

        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("SoGiaNCC");

        string[] headers =
        [
            "STT",
            "Mã vật tư",
            "Tên vật tư",
            "Nhà cung cấp",
            "ĐVT",
            "Barem (Kg/ĐVT)",
            "Đơn giá (chưa VAT)",
            "Tiền tệ",
            "Đã gồm VAT",
            "VAT (%)",
            "Hiệu lực từ",
            "Hiệu lực đến",
            "Trạng thái",
            "Nguồn",
            "Lý do chênh lệch giá",
            "Ghi chú",
            "Người tạo",
            "Người duyệt",
            "Ngày duyệt"
        ];

        for (var col = 0; col < headers.Length; col++)
        {
            var cell = ws.Cell(1, col + 1);
            cell.Value = headers[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1E40AF");
            cell.Style.Font.FontColor = XLColor.White;
        }

        for (var i = 0; i < list.Items.Count; i++)
        {
            var item = list.Items[i];
            var r = i + 2;
            ws.Cell(r, 1).Value = i + 1;
            ws.Cell(r, 2).Value = item.MaterialCode;
            ws.Cell(r, 3).Value = item.MaterialName;
            ws.Cell(r, 4).Value = item.SupplierName ?? "Chung";
            ws.Cell(r, 5).Value = item.Unit;
            if (item.KgPerUnit.HasValue) ws.Cell(r, 6).Value = item.KgPerUnit.Value;
            ws.Cell(r, 7).Value = item.UnitPrice;
            ws.Cell(r, 7).Style.NumberFormat.Format = "#,##0.##";
            ws.Cell(r, 8).Value = item.Currency;
            ws.Cell(r, 9).Value = item.VatIncluded ? "Có" : "Không";
            if (item.VatRate.HasValue) ws.Cell(r, 10).Value = item.VatRate.Value;
            ws.Cell(r, 11).Value = item.ValidFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            ws.Cell(r, 12).Value = item.ValidTo?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
            ws.Cell(r, 13).Value = item.Status;
            ws.Cell(r, 14).Value = item.Source;
            ws.Cell(r, 15).Value = item.PriceDeviationReason ?? "";
            ws.Cell(r, 16).Value = item.Note ?? "";
            ws.Cell(r, 17).Value = item.CreatedByName;
            ws.Cell(r, 18).Value = item.ApprovedByName ?? "";
            ws.Cell(r, 19).Value = item.ApprovedAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";
        }

        ws.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    public async Task<SupplierPriceBookSettingsDto> GetSettingsAsync(CancellationToken ct = default)
    {
        var row = await db.WmsSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == WmsSettingsKeys.SupplierPriceBookSettings, ct);

        if (row is null || string.IsNullOrWhiteSpace(row.Value))
            return DefaultSettings;

        try
        {
            return JsonSerializer.Deserialize<SupplierPriceBookSettingsDto>(row.Value, JsonOptions) ?? DefaultSettings;
        }
        catch (JsonException)
        {
            return DefaultSettings;
        }
    }

    public async Task<SupplierPriceBookSettingsDto> UpdateSettingsAsync(
        UpdateSupplierPriceBookSettingsRequest request,
        CancellationToken ct = default)
    {
        if (request.DeviationThresholdPercent is < 1m or > 500m)
            throw new DomainRuleException("Ngưỡng chênh lệch giá phải nằm trong khoảng 1% – 500%.");

        if (request.ExpiringSoonDays is < 1 or > 365)
            throw new DomainRuleException("Số ngày cảnh báo sắp hết hạn phải nằm trong khoảng 1 – 365 ngày.");

        var value = new SupplierPriceBookSettingsDto(
            request.DeviationThresholdPercent,
            request.ExpiringSoonDays,
            request.RequireDeviationReason,
            request.BlockExpiredOnPo);

        var serialized = JsonSerializer.Serialize(value, JsonOptions);
        var row = await db.WmsSettings
            .FirstOrDefaultAsync(s => s.Key == WmsSettingsKeys.SupplierPriceBookSettings, ct);

        if (row is null)
        {
            db.WmsSettings.Add(new WmsSetting
            {
                Key = WmsSettingsKeys.SupplierPriceBookSettings,
                Value = serialized,
            });
        }
        else
        {
            row.Value = serialized;
            row.UpdatedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        return value;
    }

    public byte[] BuildImportTemplate()
    {
        using var workbook = new XLWorkbook();
        var ws = workbook.Worksheets.Add("BangGiaNCC");

        string[] headers =
        [
            "Mã vật tư (*)",
            "Mã/Tên NCC (tuỳ chọn)",
            "ĐVT",
            "Barem (Kg/ĐVT)",
            "Đơn giá (chưa VAT) (*)",
            "Ngày hiệu lực (YYYY-MM-DD)",
            "Hiệu lực đến (YYYY-MM-DD)",
            "Ghi chú",
            "Lý do chênh lệch giá (>30%)"
        ];

        for (var col = 0; col < headers.Length; col++)
        {
            var cell = ws.Cell(1, col + 1);
            cell.Value = headers[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1E40AF");
            cell.Style.Font.FontColor = XLColor.White;
        }

        ws.Cell(2, 1).Value = "VT-001";
        ws.Cell(2, 2).Value = "NCC-001";
        ws.Cell(2, 3).Value = "Cây";
        ws.Cell(2, 4).Value = 12.5m;
        ws.Cell(2, 5).Value = 450000m;
        ws.Cell(2, 6).Value = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        ws.Cell(2, 7).Value = "";
        ws.Cell(2, 8).Value = "Báo giá định kỳ quý";
        ws.Cell(2, 9).Value = "";

        ws.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        workbook.SaveAs(ms);
        return ms.ToArray();
    }

    public async Task<SupplierPriceImportPreviewResponseDto> PreviewImportAsync(
        Stream stream,
        CancellationToken ct = default)
    {
        using var workbook = new XLWorkbook(stream);
        var ws = workbook.Worksheets.FirstOrDefault(w => w.RowsUsed().Any())
            ?? workbook.Worksheets.FirstOrDefault();

        if (ws is null || !ws.RowsUsed().Any())
        {
            return new SupplierPriceImportPreviewResponseDto(0, 0, 0, 0, []);
        }

        var materials = await db.Materials.AsNoTracking()
            .ToDictionaryAsync(m => m.MaterialCode, StringComparer.OrdinalIgnoreCase, ct);
        var allSuppliers = await db.Suppliers.AsNoTracking().ToListAsync(ct);
        var suppliersByCode = allSuppliers
            .GroupBy(s => s.SupplierCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var suppliersByName = allSuppliers
            .Where(s => !string.IsNullOrWhiteSpace(s.SupplierName))
            .GroupBy(s => s.SupplierName.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var activePrices = await db.SupplierPriceEntries.AsNoTracking()
            .Where(x => x.Status == SupplierPriceStatuses.Active)
            .OrderByDescending(x => x.ValidFrom)
            .ThenByDescending(x => x.ApprovedAt)
            .ThenByDescending(x => x.CreatedAt)
            .ToListAsync(ct);

        var settings = await GetSettingsAsync(ct);
        var thresholdRatio = settings.DeviationThresholdPercent / 100m;

        var colMap = DetectImportColumns(ws.Row(1));
        var maxRow = ws.LastRowUsed()?.RowNumber() ?? 1;
        var previewRows = new List<SupplierPriceImportPreviewRowDto>();

        for (var r = 2; r <= maxRow; r++)
        {
            var row = ws.Row(r);
            var materialCode = row.Cell(colMap.MaterialCode).GetString().Trim();
            var supplierKey = row.Cell(colMap.Supplier).GetString().Trim();
            var unitRaw = row.Cell(colMap.Unit).GetString().Trim();
            var kgPerUnitRaw = row.Cell(colMap.KgPerUnit).GetString().Trim();
            var unitPriceRaw = row.Cell(colMap.UnitPrice).GetString().Trim();
            var currencyRaw = colMap.Currency > 0 ? row.Cell(colMap.Currency).GetString().Trim() : "";
            var vatIncRaw = colMap.VatIncluded > 0 ? row.Cell(colMap.VatIncluded).GetString().Trim() : "";
            var vatRateRaw = colMap.VatRate > 0 ? row.Cell(colMap.VatRate).GetString().Trim() : "";
            var minQtyRaw = colMap.MinQty > 0 ? row.Cell(colMap.MinQty).GetString().Trim() : "";
            var leadTimeRaw = colMap.LeadTimeDays > 0 ? row.Cell(colMap.LeadTimeDays).GetString().Trim() : "";
            var validFromRaw = row.Cell(colMap.ValidFrom).GetString().Trim();
            var validToRaw = row.Cell(colMap.ValidTo).GetString().Trim();
            var noteRaw = row.Cell(colMap.Note).GetString().Trim();
            var deviationReasonRaw = row.Cell(colMap.DeviationReason).GetString().Trim();

            if (string.IsNullOrWhiteSpace(materialCode)
                && string.IsNullOrWhiteSpace(supplierKey)
                && string.IsNullOrWhiteSpace(unitPriceRaw))
            {
                continue;
            }

            var errors = new List<string>();
            Material? material = null;
            if (string.IsNullOrWhiteSpace(materialCode))
            {
                errors.Add("Mã vật tư không được để trống.");
            }
            else if (!materials.TryGetValue(materialCode, out material))
            {
                errors.Add($"Mã vật tư '{materialCode}' không tồn tại.");
            }

            Supplier? supplier = null;
            if (!string.IsNullOrWhiteSpace(supplierKey))
            {
                if (!suppliersByCode.TryGetValue(supplierKey, out supplier)
                    && !suppliersByName.TryGetValue(supplierKey, out supplier))
                {
                    errors.Add($"Nhà cung cấp '{supplierKey}' không tồn tại.");
                }
            }

            var unit = !string.IsNullOrWhiteSpace(unitRaw)
                ? unitRaw
                : (material?.Unit ?? string.Empty);
            if (string.IsNullOrWhiteSpace(unit))
                errors.Add("Đơn vị tính không được để trống.");

            decimal unitPrice = 0;
            if (!TryParseDecimal(row.Cell(colMap.UnitPrice), unitPriceRaw, out unitPrice) || unitPrice <= 0)
                errors.Add("Đơn giá phải lớn hơn 0.");

            decimal? kgPerUnit = null;
            if (!string.IsNullOrWhiteSpace(kgPerUnitRaw))
            {
                if (TryParseDecimal(row.Cell(colMap.KgPerUnit), kgPerUnitRaw, out var parsedKg) && parsedKg >= 0)
                    kgPerUnit = parsedKg;
                else
                    errors.Add("Kg/ĐVT không hợp lệ.");
            }

            var currency = string.IsNullOrWhiteSpace(currencyRaw) ? "VND" : currencyRaw.ToUpperInvariant();
            var vatIncluded = ParseBool(vatIncRaw);

            decimal? vatRate = null;
            if (colMap.VatRate > 0 && !string.IsNullOrWhiteSpace(vatRateRaw))
            {
                if (TryParseDecimal(row.Cell(colMap.VatRate), vatRateRaw, out var parsedVat) && parsedVat >= 0)
                    vatRate = parsedVat;
                else
                    errors.Add("Thuế suất VAT không hợp lệ.");
            }

            decimal? minQty = null;
            if (colMap.MinQty > 0 && !string.IsNullOrWhiteSpace(minQtyRaw))
            {
                if (TryParseDecimal(row.Cell(colMap.MinQty), minQtyRaw, out var parsedMin) && parsedMin >= 0)
                    minQty = parsedMin;
                else
                    errors.Add("SL tối thiểu không hợp lệ.");
            }

            int? leadTimeDays = null;
            if (colMap.LeadTimeDays > 0 && !string.IsNullOrWhiteSpace(leadTimeRaw))
            {
                if (int.TryParse(leadTimeRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLead) && parsedLead >= 0)
                    leadTimeDays = parsedLead;
                else
                    errors.Add("Thời gian giao (ngày) không hợp lệ.");
            }

            DateOnly? validFrom = DateOnly.FromDateTime(DateTime.UtcNow);
            if (!string.IsNullOrWhiteSpace(validFromRaw))
            {
                if (TryParseDateOnly(row.Cell(colMap.ValidFrom), validFromRaw, out var parsedFrom))
                    validFrom = parsedFrom;
                else
                {
                    validFrom = null;
                    errors.Add("Ngày hiệu lực từ không hợp lệ (định dạng YYYY-MM-DD).");
                }
            }

            DateOnly? validTo = null;
            if (!string.IsNullOrWhiteSpace(validToRaw))
            {
                if (TryParseDateOnly(row.Cell(colMap.ValidTo), validToRaw, out var parsedTo))
                    validTo = parsedTo;
                else
                    errors.Add("Ngày hiệu lực đến không hợp lệ (định dạng YYYY-MM-DD).");
            }

            if (validFrom is not null && validTo is not null && validTo < validFrom)
                errors.Add("Ngày hết hiệu lực phải lớn hơn hoặc bằng ngày bắt đầu.");

            var hasWarning = false;
            decimal? deviationPct = null;
            string? warningMessage = null;

            if (material is not null && unitPrice > 0 && !string.IsNullOrWhiteSpace(unit))
            {
                var latest = activePrices.FirstOrDefault(x =>
                    x.SupplierId == supplier?.Id
                    && string.Equals(x.MaterialCode, material.MaterialCode, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(x.Unit, unit, StringComparison.OrdinalIgnoreCase));

                if (latest is not null && latest.UnitPrice > 0)
                {
                    var deviation = Math.Abs(unitPrice - latest.UnitPrice) / latest.UnitPrice;
                    if (deviation > thresholdRatio)
                    {
                        hasWarning = true;
                        deviationPct = Math.Round(deviation * 100m, 1);
                        warningMessage = $"Đơn giá chênh lệch {deviationPct}% (>{settings.DeviationThresholdPercent:0.##}%) so với giá hiệu lực hiện tại ({latest.UnitPrice:N0} {latest.Currency}).";
                    }
                }
            }

            previewRows.Add(new SupplierPriceImportPreviewRowDto(
                RowIndex: r,
                MaterialCode: material?.MaterialCode ?? materialCode,
                MaterialName: material?.MaterialName,
                SupplierId: supplier?.Id,
                SupplierCode: supplier?.SupplierCode ?? (string.IsNullOrWhiteSpace(supplierKey) ? null : supplierKey),
                SupplierName: supplier?.SupplierName,
                Unit: unit,
                KgPerUnit: kgPerUnit,
                UnitPrice: unitPrice,
                Currency: currency,
                VatIncluded: vatIncluded,
                VatRate: vatRate,
                MinQty: minQty,
                LeadTimeDays: leadTimeDays,
                ValidFrom: validFrom,
                ValidTo: validTo,
                Note: string.IsNullOrWhiteSpace(noteRaw) ? null : noteRaw,
                IsValid: errors.Count == 0,
                Errors: errors,
                HasPriceDeviationWarning: hasWarning,
                DeviationPct: deviationPct,
                WarningMessage: warningMessage,
                PriceDeviationReason: string.IsNullOrWhiteSpace(deviationReasonRaw) ? null : deviationReasonRaw));
        }

        return new SupplierPriceImportPreviewResponseDto(
            TotalRows: previewRows.Count,
            ValidRows: previewRows.Count(x => x.IsValid),
            ErrorRows: previewRows.Count(x => !x.IsValid),
            WarningRows: previewRows.Count(x => x.HasPriceDeviationWarning),
            Rows: previewRows);
    }

    public async Task<SupplierPriceImportCommitResultDto> CommitImportAsync(
        SupplierPriceImportCommitRequest request,
        CancellationToken ct = default)
    {
        if (request.Rows is null || request.Rows.Count == 0)
            return new SupplierPriceImportCommitResultDto(0, 0, 0, 0, [], []);

        var materials = await db.Materials.AsNoTracking()
            .ToDictionaryAsync(m => m.MaterialCode, StringComparer.OrdinalIgnoreCase, ct);
        var suppliers = await db.Suppliers.AsNoTracking()
            .ToDictionaryAsync(s => s.Id, ct);

        var existingImported = await db.SupplierPriceEntries.AsNoTracking()
            .Where(x => x.Source == SupplierPriceSources.Import
                        && (x.Status == SupplierPriceStatuses.Pending || x.Status == SupplierPriceStatuses.Active))
            .Select(x => new
            {
                x.SupplierId,
                x.MaterialCode,
                x.Unit,
                x.UnitPrice,
                x.ValidFrom,
            })
            .ToListAsync(ct);

        var existingKeys = existingImported
            .Select(x => BuildImportIdempotencyKey(x.SupplierId, x.MaterialCode, x.Unit, x.UnitPrice, x.ValidFrom))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var now = DateTime.UtcNow;
        var actorName = ResolveActorName();
        var toInsert = new List<SupplierPriceEntry>();
        var errors = new List<string>();
        var skipped = 0;

        for (var i = 0; i < request.Rows.Count; i++)
        {
            var row = request.Rows[i];
            var rowLabel = $"Dòng {i + 1}";

            if (string.IsNullOrWhiteSpace(row.MaterialCode) || !materials.TryGetValue(row.MaterialCode.Trim(), out var material))
            {
                errors.Add($"{rowLabel}: Mã vật tư '{row.MaterialCode}' không tồn tại.");
                continue;
            }

            if (row.UnitPrice <= 0)
            {
                errors.Add($"{rowLabel}: Đơn giá phải lớn hơn 0.");
                continue;
            }

            Supplier? supplier = null;
            if (row.SupplierId is > 0 && !suppliers.TryGetValue(row.SupplierId.Value, out supplier))
            {
                errors.Add($"{rowLabel}: Nhà cung cấp id={row.SupplierId.Value} không tồn tại.");
                continue;
            }

            if (row.ValidTo is not null && row.ValidTo < row.ValidFrom)
            {
                errors.Add($"{rowLabel}: Ngày hết hiệu lực nhỏ hơn ngày bắt đầu.");
                continue;
            }

            var unit = string.IsNullOrWhiteSpace(row.Unit) ? material.Unit : row.Unit.Trim();
            var key = BuildImportIdempotencyKey(supplier?.Id, material.MaterialCode, unit, row.UnitPrice, row.ValidFrom);
            if (!existingKeys.Add(key))
            {
                skipped++;
                continue;
            }

            toInsert.Add(new SupplierPriceEntry
            {
                Id = Guid.NewGuid(),
                MaterialCode = material.MaterialCode,
                MaterialName = material.MaterialName,
                SupplierId = supplier?.Id,
                SupplierName = supplier?.SupplierName,
                Unit = unit,
                KgPerUnit = row.KgPerUnit,
                UnitPrice = row.UnitPrice,
                Currency = string.IsNullOrWhiteSpace(row.Currency) ? "VND" : row.Currency.Trim().ToUpperInvariant(),
                VatIncluded = row.VatIncluded,
                VatRate = row.VatRate,
                MinQty = row.MinQty,
                LeadTimeDays = row.LeadTimeDays,
                ValidFrom = row.ValidFrom,
                ValidTo = row.ValidTo,
                Status = SupplierPriceStatuses.Pending,
                Source = SupplierPriceSources.Import,
                Note = TrimOrNull(row.Note, 2000),
                PriceDeviationReason = TrimOrNull(row.PriceDeviationReason, 500),
                CreatedById = currentUser.Id,
                CreatedByName = actorName,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        if (toInsert.Count > 0)
        {
            db.SupplierPriceEntries.AddRange(toInsert);
            await db.SaveChangesAsync(ct);
        }

        return new SupplierPriceImportCommitResultDto(
            TotalRows: request.Rows.Count,
            InsertedCount: toInsert.Count,
            SkippedCount: skipped,
            FailedCount: errors.Count,
            Errors: errors,
            InsertedItems: toInsert.Select(ToDto).ToList());
    }

    private async Task EnsurePriceDeviationValidAsync(
        int? supplierId,
        string materialCode,
        string unit,
        decimal unitPrice,
        string? priceDeviationReason,
        SupplierPriceBookSettingsDto settings,
        CancellationToken ct)
    {
        if (!settings.RequireDeviationReason)
            return;

        var latestActive = await db.SupplierPriceEntries.AsNoTracking()
            .Where(x => x.SupplierId == supplierId
                        && x.MaterialCode == materialCode
                        && x.Unit == unit
                        && x.Status == SupplierPriceStatuses.Active)
            .OrderByDescending(x => x.ValidFrom)
            .ThenByDescending(x => x.ApprovedAt)
            .ThenByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (latestActive is null || latestActive.UnitPrice <= 0)
            return;

        var thresholdRatio = settings.DeviationThresholdPercent / 100m;
        var deviation = Math.Abs(unitPrice - latestActive.UnitPrice) / latestActive.UnitPrice;
        if (deviation > thresholdRatio && string.IsNullOrWhiteSpace(priceDeviationReason))
        {
            throw new DomainRuleException(
                $"Đơn giá mới chênh lệch {Math.Round(deviation * 100m, 1)}% (>{settings.DeviationThresholdPercent:0.##}%) so với giá hiệu lực gần nhất ({latestActive.UnitPrice:N0} {latestActive.Currency}). Vui lòng nhập lý do chênh lệch giá.");
        }
    }

    private async Task SupersedeActiveEntriesAsync(
        SupplierPriceEntry entry,
        DateTime now,
        string actorName,
        CancellationToken ct)
    {
        var previousActives = await db.SupplierPriceEntries
            .Where(x => x.Id != entry.Id
                        && x.SupplierId == entry.SupplierId
                        && x.MaterialCode == entry.MaterialCode
                        && x.Unit == entry.Unit
                        && x.Status == SupplierPriceStatuses.Active)
            .ToListAsync(ct);

        foreach (var prev in previousActives)
        {
            prev.Status = SupplierPriceStatuses.Superseded;
            if (prev.ValidTo is null)
                prev.ValidTo = entry.ValidFrom.AddDays(-1);
            prev.UpdatedAt = now;
        }

        entry.Status = SupplierPriceStatuses.Active;
        entry.ApprovedById = currentUser.Id;
        entry.ApprovedByName = actorName;
        entry.ApprovedAt = now;
        entry.UpdatedAt = now;
    }

    private async Task<HashSet<int>> DescendantCategoryIdsAsync(int rootId, CancellationToken ct)
    {
        var all = await db.MaterialCategories.AsNoTracking()
            .Select(c => new { c.Id, c.ParentId })
            .ToListAsync(ct);
        var byParent = all.GroupBy(c => c.ParentId ?? 0)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Id).ToList());
        var set = new HashSet<int> { rootId };
        var stack = new Stack<int>();
        stack.Push(rootId);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!byParent.TryGetValue(id, out var kids)) continue;
            foreach (var kid in kids)
            {
                if (set.Add(kid)) stack.Push(kid);
            }
        }
        return set;
    }

    private string ResolveActorName() =>
        string.IsNullOrWhiteSpace(currentUser.Name)
            ? (string.IsNullOrWhiteSpace(currentUser.Email) ? "System" : currentUser.Email)
            : currentUser.Name;

    private static string NormalizeSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
            return SupplierPriceSources.Manual;

        return source.Trim().ToUpperInvariant() switch
        {
            "MANUAL" => SupplierPriceSources.Manual,
            "IMPORT" => SupplierPriceSources.Import,
            "RFQ" => SupplierPriceSources.Rfq,
            "PO" => SupplierPriceSources.Po,
            _ => throw new DomainRuleException($"Nguồn giá '{source}' không hợp lệ."),
        };
    }

    private static string? TrimOrNull(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string BuildImportIdempotencyKey(
        int? supplierId,
        string materialCode,
        string unit,
        decimal unitPrice,
        DateOnly validFrom) =>
        $"{supplierId?.ToString(CultureInfo.InvariantCulture) ?? "null"}|{materialCode.Trim()}|{unit.Trim()}|{unitPrice.ToString("0.00", CultureInfo.InvariantCulture)}|{validFrom:yyyy-MM-dd}";

    private static bool TryParseDecimal(IXLCell cell, string raw, out decimal value)
    {
        if (cell.DataType == XLDataType.Number)
        {
            value = Convert.ToDecimal(cell.GetDouble(), CultureInfo.InvariantCulture);
            return true;
        }
        var cleaned = raw.Replace(",", "").Trim();
        return decimal.TryParse(cleaned, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryParseDateOnly(IXLCell cell, string raw, out DateOnly date)
    {
        if (cell.DataType == XLDataType.DateTime)
        {
            date = DateOnly.FromDateTime(cell.GetDateTime());
            return true;
        }
        return DateOnly.TryParseExact(raw, ["yyyy-MM-dd", "dd/MM/yyyy", "d/M/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date)
            || DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static bool ParseBool(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var norm = raw.Trim().ToLowerInvariant();
        return norm is "có" or "co" or "true" or "1" or "yes" or "x";
    }

    private static SupplierPriceEntryDto ToDto(SupplierPriceEntry x) => new(
        x.Id,
        x.MaterialCode,
        x.MaterialName,
        x.SupplierId,
        x.SupplierName,
        x.Unit,
        x.KgPerUnit,
        x.UnitPrice,
        x.Currency,
        x.VatIncluded,
        x.VatRate,
        x.MinQty,
        x.LeadTimeDays,
        x.ValidFrom,
        x.ValidTo,
        x.Status,
        x.Source,
        x.Note,
        x.RejectReason,
        x.PriceDeviationReason,
        x.ImageUrl,
        x.CreatedById,
        x.CreatedByName,
        x.ApprovedById,
        x.ApprovedByName,
        x.ApprovedAt,
        x.CreatedAt,
        x.UpdatedAt);

    private sealed record ImportColumnMap(
        int MaterialCode,
        int Supplier,
        int Unit,
        int KgPerUnit,
        int UnitPrice,
        int Currency,
        int VatIncluded,
        int VatRate,
        int MinQty,
        int LeadTimeDays,
        int ValidFrom,
        int ValidTo,
        int Note,
        int DeviationReason);

    private static ImportColumnMap DetectImportColumns(IXLRow headerRow)
    {
        var lastCol = headerRow.LastCellUsed()?.Address.ColumnNumber ?? 0;
        int colMaterial = 1, colSupplier = 2, colUnit = 3, colKg = 4, colPrice = 5;
        int colCurrency = 0, colVatInc = 0, colVatRate = 0, colMinQty = 0, colLead = 0;
        int colFrom = 6, colTo = 7, colNote = 8, colReason = 9;

        for (var c = 1; c <= lastCol; c++)
        {
            var raw = headerRow.Cell(c).GetString().Trim();
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var h = raw.ToLowerInvariant();

            if (h.Contains("mã vật tư") || h.Contains("ma vat tu")) colMaterial = c;
            else if (h.Contains("ncc") || h.Contains("nhà cung cấp")) colSupplier = c;
            else if (h.Contains("barem") || h.Contains("kg/đvt") || h.Contains("kg/dvt")) colKg = c;
            else if (h == "đvt" || h == "dvt" || h.Contains("đơn vị tính")) colUnit = c;
            else if (h.Contains("đơn giá") || h.Contains("don gia")) colPrice = c;
            else if (h.Contains("tiền tệ") || h.Contains("tien te")) colCurrency = c;
            else if (h.Contains("đã gồm vat") || h.Contains("da gom vat")) colVatInc = c;
            else if (h.Contains("thuế suất") || h.Contains("vat (%)")) colVatRate = c;
            else if (h.Contains("sl tối thiểu") || h.Contains("moq")) colMinQty = c;
            else if (h.Contains("thời gian giao") || h.Contains("lead time")) colLead = c;
            else if (h.Contains("hiệu lực từ") || h.Contains("ngày hiệu lực")) colFrom = c;
            else if (h.Contains("hiệu lực đến")) colTo = c;
            else if (h.Contains("ghi chú")) colNote = c;
            else if (h.Contains("chênh lệch") || h.Contains("lý do")) colReason = c;
        }

        return new ImportColumnMap(
            colMaterial, colSupplier, colUnit, colKg, colPrice,
            colCurrency, colVatInc, colVatRate, colMinQty, colLead,
            colFrom, colTo, colNote, colReason);
    }
}
