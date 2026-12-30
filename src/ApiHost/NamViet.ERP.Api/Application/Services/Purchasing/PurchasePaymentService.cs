using System.Text.Json;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Mappers.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Helpers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public interface IPurchasePaymentService
{
    Task<PurchasePaymentPagedResponse> ListAsync(
        int page,
        int pageSize,
        string? poCode,
        string? status,
        string? search,
        CancellationToken ct = default);

    Task<PurchasePaymentDto?> GetByCodeAsync(string code, CancellationToken ct = default);
    Task<PurchasePaymentNextStageDto?> GetNextStageAsync(string poCode, CancellationToken ct = default);
    Task<PurchasePaymentDto> CreateFromPoAsync(CreatePurchasePaymentRequest request, CancellationToken ct = default);
    Task<PurchasePaymentDto> SubmitAsync(string code, CancellationToken ct = default);
    Task<PurchasePaymentDto> MarkPaidAsync(string code, CancellationToken ct = default);
    Task<PurchasePaymentDto> CancelAsync(string code, CancellationToken ct = default);
}

public sealed class PurchasePaymentService(
    WarehouseDbContext db,
    IPurchasePaymentCodeGenerator codeGenerator,
    ICurrentUser currentUser,
    IActivityEventWriter activity,
    IValidator<CreatePurchasePaymentRequest> createValidator) : IPurchasePaymentService
{
    public async Task<PurchasePaymentPagedResponse> ListAsync(
        int page,
        int pageSize,
        string? poCode,
        string? status,
        string? search,
        CancellationToken ct = default)
    {
        (page, pageSize) = Paging.Normalize(page, pageSize);

        var q = db.PurchasePayments.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(poCode))
            q = q.Where(p => p.PoCode == poCode.Trim());
        if (!string.IsNullOrWhiteSpace(status))
            q = q.Where(p => p.Status == status.Trim());
        var s = VietnameseTextSearch.Fold(search);
        if (s.Length > 0)
        {
            q = q.Where(p =>
                VietnameseTextSearch.Fold(p.Code).Contains(s) ||
                VietnameseTextSearch.Fold(p.PoCode).Contains(s) ||
                VietnameseTextSearch.Fold(p.SupplierNameSnapshot).Contains(s) ||
                VietnameseTextSearch.Fold(p.InvoiceNo).Contains(s));
        }

        var total = await q.CountAsync(ct);
        var items = await q
            .OrderByDescending(p => p.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        return new PurchasePaymentPagedResponse(
            items.Select(PurchasingMapper.ToPaymentDto).ToList(),
            total, page, pageSize, totalPages);
    }

    public async Task<PurchasePaymentDto?> GetByCodeAsync(string code, CancellationToken ct = default)
    {
        var item = await db.PurchasePayments.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Code == code, ct);
        return item is null ? null : PurchasingMapper.ToPaymentDto(item);
    }

    public async Task<PurchasePaymentNextStageDto?> GetNextStageAsync(string poCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(poCode))
            return null;

        var code = poCode.Trim();
        var order = await db.PurchaseOrders.AsNoTracking()
            .Include(o => o.Items)
            .Include(o => o.Installments)
                .ThenInclude(i => i.Documents)
            .FirstOrDefaultAsync(o => o.Code == code, ct);
        if (order is null)
            return null;

        var next = await ResolveNextStageAsync(order, ct);
        if (next is null)
            return null;

        var preVat = StageAmount(order.TotalAmount, next.Percent);
        var orderedItems = order.Items.OrderBy(i => i.Id).ToList();
        var defaultVatLines = orderedItems.Select(item =>
        {
            var itemTotal = PurchasingMapper.ComputePoLineAmount(item.Ordered, item.PoPrice, item.KgPerUnit);
            var linePreVat = Math.Round(itemTotal * next.Percent / 100m, 2);
            var lineVat = Math.Round(linePreVat * item.VatPercent / 100m, 2);
            return new PurchasePaymentVatLineDto(item.Id, item.Name, linePreVat, item.VatPercent, lineVat);
        }).ToList();

        decimal defaultVatAmount = 0m;
        decimal? defaultVatPercent = null;
        if (orderedItems.Any(i => i.VatPercent > 0m))
        {
            defaultVatAmount = Math.Round(defaultVatLines.Sum(l => l.VatAmount), 2);
            var distinctRates = orderedItems
                .Where(i => i.Ordered > 0m)
                .Select(i => i.VatPercent)
                .Distinct()
                .ToList();
            if (distinctRates.Count == 1)
                defaultVatPercent = distinctRates[0];
        }

        return new PurchasePaymentNextStageDto(
            order.Code,
            next.StageNumber,
            order.Installments.Count,
            next.Percent,
            preVat,
            order.TotalAmount,
            GetMissingRequiredDocs(next),
            PreVatAmount: preVat,
            VatPercent: defaultVatPercent,
            VatAmount: defaultVatAmount,
            DefaultVatLines: orderedItems.Count > 0 ? defaultVatLines : null);
    }

    public async Task<PurchasePaymentDto> CreateFromPoAsync(
        CreatePurchasePaymentRequest request, CancellationToken ct = default)
    {
        await createValidator.ValidateAndThrowAsync(request, ct);

        if (string.IsNullOrWhiteSpace(request.PoCode))
            throw new PurchasingConflictException("PoCode là bắt buộc.");
        if (request.DueDate == default)
            throw new PurchasingConflictException("Hạn thanh toán là bắt buộc.");
        if (request.VatPercent is < 0m or > 100m)
            throw new PurchasingConflictException("Thuế suất VAT phải từ 0% đến 100%.");
        if (request.VatAmount is < 0m)
            throw new PurchasingConflictException("Tiền thuế VAT không được âm.");

        var vatScope = NormalizeVatScope(request.VatScope);

        var poCode = request.PoCode.Trim();
        var order = await db.PurchaseOrders
            .Include(o => o.Supplier)
            .Include(o => o.Items)
            .Include(o => o.Installments)
                .ThenInclude(i => i.Documents)
            .FirstOrDefaultAsync(o => o.Code == poCode, ct)
            ?? throw new PurchasingConflictException($"Không tìm thấy PO '{poCode}'.");

        if (!string.Equals(order.ApprovalStatus, PurchaseOrderApprovalStatuses.Approved, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ tạo DNTT cho PO đã duyệt.");

        if (order.Installments.Count == 0)
            throw new PurchasingConflictException("PO chưa có đợt thanh toán — không thể tạo DNTT.");

        var stage = await ResolveNextStageAsync(order, ct)
            ?? throw new PurchasingConflictException(
                $"PO '{poCode}' không còn đợt nào cần tạo DNTT (đã đủ hoặc đang chờ thanh toán đợt hiện tại).");

        var missingDocs = GetMissingRequiredDocs(stage);
        if (missingDocs.Count > 0)
            throw new PurchasingConflictException(
                $"Chưa đủ chứng từ bắt buộc cho đợt {stage.StageNumber}: {string.Join(", ", missingDocs)}.");

        var preVat = StageAmount(order.TotalAmount, stage.Percent);
        if (preVat <= 0)
            throw new PurchasingConflictException("Số tiền đợt thanh toán phải > 0.");

        var effectiveVatBasePercent = ResolveVatBasePercent(vatScope, stage.Percent, request.VatBasePercent);
        var (vatAmount, vatLines, maxPoVatAllowed) = ComputeVatAndLimit(order, effectiveVatBasePercent, request);
        var amount = Math.Round(preVat + vatAmount, 2);
        var vatLinesJson = vatLines is { Count: > 0 } ? JsonSerializer.Serialize(vatLines) : null;
        var effectiveHeaderVatPercent = ResolveHeaderVatPercent(order, request);

        return await SequentialCodeHelper.ExecuteWithUniqueRetryAsync(async () =>
        {
            db.ChangeTracker.Clear();

            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await TicketCodeAllocator.AcquireNamedLockAsync(db, "pur_payment_code", ct);

            var reloadedOrder = await db.PurchaseOrders
                .Include(o => o.Supplier)
                .Include(o => o.Items)
                .Include(o => o.Installments)
                    .ThenInclude(i => i.Documents)
                .FirstOrDefaultAsync(o => o.Code == poCode, ct)
                ?? throw new PurchasingConflictException($"Không tìm thấy PO '{poCode}'.");

            var reloadedStage = await ResolveNextStageAsync(reloadedOrder, ct)
                ?? throw new PurchasingConflictException(
                    $"PO '{poCode}' không còn đợt nào cần tạo DNTT (đã đủ hoặc đang chờ thanh toán đợt hiện tại).");

            var priorVat = await db.PurchasePayments
                .Where(p => p.PoCode == poCode && p.Status != PurchasePaymentStatuses.Cancelled)
                .SumAsync(p => p.VatAmount, ct);

            if (priorVat + vatAmount > maxPoVatAllowed)
                throw new PurchasingConflictException(
                    $"Tổng tiền VAT lũy kế các đợt ({priorVat + vatAmount:N0} đ) vượt quá giới hạn VAT của PO ({maxPoVatAllowed:N0} đ). Vui lòng kiểm tra lại phạm vi hóa đơn.");

            var code = await codeGenerator.NextAsync(ct);
            var now = DateTime.UtcNow;
            var payment = new PurchasePayment
            {
                Code = code,
                PoCode = poCode,
                StageNumber = reloadedStage.StageNumber,
                SupplierId = reloadedOrder.SupplierId,
                SupplierNameSnapshot = reloadedOrder.SupplierNameSnapshot ?? reloadedOrder.Supplier?.SupplierName,
                InvoiceNo = string.IsNullOrWhiteSpace(request.InvoiceNo) ? null : request.InvoiceNo.Trim(),
                PreVatAmount = preVat,
                VatPercent = effectiveHeaderVatPercent,
                VatAmount = vatAmount,
                VatScope = vatScope,
                VatBasePercent = Math.Round(effectiveVatBasePercent, 2),
                VatLinesJson = vatLinesJson,
                Amount = amount,
                DueDate = request.DueDate,
                Status = PurchasePaymentStatuses.Draft,
                Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
                CreatedById = CreatedByResolver.ResolveId(currentUser),
                CreatedByName = CreatedByResolver.Resolve(currentUser),
                CreatedAt = now,
                UpdatedAt = now,
            };

            db.PurchasePayments.Add(payment);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);

            await activity.WriteAsync(new ActivityEventWriteRequest(
                ActivityModules.Purchasing,
                ActivityActions.PaymentCreated,
                $"Tạo đề nghị thanh toán [{code}] đợt {reloadedStage.StageNumber}/{reloadedOrder.Installments.Count} cho {poCode}",
                ActivityCategories.Payment,
                EntityType: "purchase_payment",
                EntityCode: code), ct);

            return PurchasingMapper.ToPaymentDto(payment);
        }, ct: ct);
    }

    public async Task<PurchasePaymentDto> SubmitAsync(string code, CancellationToken ct = default)
    {
        var payment = await FindTrackedAsync(code, ct);
        if (!string.Equals(payment.Status, PurchasePaymentStatuses.Draft, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ DNTT ở trạng thái Nháp mới gửi được.");

        payment.Status = PurchasePaymentStatuses.Submitted;
        payment.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PaymentSubmitted,
            $"Gửi đề nghị thanh toán [{payment.Code}] đợt {payment.StageNumber}",
            ActivityCategories.Payment,
            EntityType: "purchase_payment",
            EntityCode: payment.Code), ct);

        return PurchasingMapper.ToPaymentDto(payment);
    }

    public async Task<PurchasePaymentDto> MarkPaidAsync(string code, CancellationToken ct = default)
    {
        var payment = await FindTrackedAsync(code, ct);
        if (!string.Equals(payment.Status, PurchasePaymentStatuses.Submitted, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ DNTT đã gửi mới xác nhận thanh toán được.");

        payment.Status = PurchasePaymentStatuses.Paid;
        var now = DateTime.UtcNow;
        payment.UpdatedAt = now;
        payment.PaidAt = now;
        payment.PaidById = currentUser.IsAuthenticated && currentUser.Id != Guid.Empty
            ? currentUser.Id
            : null;
        payment.PaidByName = currentUser.IsAuthenticated
            ? (string.IsNullOrWhiteSpace(currentUser.Name) ? currentUser.Email : currentUser.Name)
            : null;

        await db.SaveChangesAsync(ct);

        var order = await db.PurchaseOrders
            .Include(o => o.Installments)
            .FirstOrDefaultAsync(o => o.Code == payment.PoCode, ct);
        if (order is not null)
        {
            await SyncPoPaymentStatusAsync(order, ct);
            order.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        await activity.WriteAsync(new ActivityEventWriteRequest(
            ActivityModules.Purchasing,
            ActivityActions.PaymentPaid,
            $"Xác nhận đã thanh toán [{payment.Code}] đợt {payment.StageNumber}",
            ActivityCategories.Payment,
            EntityType: "purchase_payment",
            EntityCode: payment.Code), ct);

        return PurchasingMapper.ToPaymentDto(payment);
    }

    public async Task<PurchasePaymentDto> CancelAsync(string code, CancellationToken ct = default)
    {
        var payment = await FindTrackedAsync(code, ct);
        if (string.Equals(payment.Status, PurchasePaymentStatuses.Paid, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("DNTT đã thanh toán không thể hủy.");
        if (string.Equals(payment.Status, PurchasePaymentStatuses.Cancelled, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("DNTT đã hủy trước đó.");

        payment.Status = PurchasePaymentStatuses.Cancelled;
        payment.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        var order = await db.PurchaseOrders
            .Include(o => o.Installments)
            .FirstOrDefaultAsync(o => o.Code == payment.PoCode, ct);
        if (order is not null)
        {
            await SyncPoPaymentStatusAsync(order, ct);
            order.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        if (!AdminRoleCheck.IsAdmin(currentUser, null))
        {
            await activity.WriteAsync(new ActivityEventWriteRequest(
                ActivityModules.Purchasing,
                ActivityActions.PaymentCancelled,
                $"Hủy đề nghị thanh toán [{payment.Code}] đợt {payment.StageNumber}",
                ActivityCategories.Payment,
                EntityType: "purchase_payment",
                EntityCode: payment.Code), ct);
        }

        return PurchasingMapper.ToPaymentDto(payment);
    }

    /// <summary>
    /// Đợt tiếp theo = đợt nhỏ nhất chưa có DNTT paid, và không có DNTT draft/submitted đang mở cho đợt đó.
    /// Tuần tự: mọi đợt trước phải đã paid.
    /// </summary>
    private async Task<PurchaseOrderInstallment?> ResolveNextStageAsync(PurchaseOrder order, CancellationToken ct)
    {
        var stages = order.Installments.OrderBy(i => i.StageNumber).ToList();
        if (stages.Count == 0)
            return null;

        var payments = await db.PurchasePayments.AsNoTracking()
            .Where(p => p.PoCode == order.Code
                        && !string.Equals(p.Status, PurchasePaymentStatuses.Cancelled))
            .ToListAsync(ct);

        foreach (var stage in stages)
        {
            var stagePayments = payments.Where(p => p.StageNumber == stage.StageNumber).ToList();
            if (stagePayments.Any(p => string.Equals(p.Status, PurchasePaymentStatuses.Paid, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (stagePayments.Any(p =>
                    string.Equals(p.Status, PurchasePaymentStatuses.Draft, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.Status, PurchasePaymentStatuses.Submitted, StringComparison.OrdinalIgnoreCase)))
                return null; // đang chờ xử lý DNTT đợt hiện tại

            // Mọi đợt trước phải paid
            var priorOk = stages
                .Where(s => s.StageNumber < stage.StageNumber)
                .All(s => payments.Any(p =>
                    p.StageNumber == s.StageNumber
                    && string.Equals(p.Status, PurchasePaymentStatuses.Paid, StringComparison.OrdinalIgnoreCase)));
            if (!priorOk)
                return null;

            return stage;
        }

        return null;
    }

    private async Task SyncPoPaymentStatusAsync(PurchaseOrder order, CancellationToken ct)
    {
        var payments = await db.PurchasePayments
            .AsNoTracking()
            .Where(p => p.PoCode == order.Code
                        && p.Status == PurchasePaymentStatuses.Paid)
            .ToListAsync(ct);

        var stageCount = order.Installments.Count;
        var paidStages = payments
            .Select(p => p.StageNumber)
            .Distinct()
            .Count();

        var paidAmount = payments.Sum(p => p.PreVatAmount > 0 ? p.PreVatAmount : Math.Max(0m, p.Amount - p.VatAmount));

        if (paidStages <= 0 && paidAmount <= 0)
        {
            order.PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid;
        }
        else if ((stageCount > 0 && paidStages >= stageCount)
                 || (order.TotalAmount > 0 && paidAmount >= order.TotalAmount - 0.01m))
        {
            order.PaymentStatus = PurchaseOrderPaymentStatuses.Paid;
        }
        else
        {
            order.PaymentStatus = PurchaseOrderPaymentStatuses.Partial;
        }

        order.PaymentWarning = false;
    }

    private static decimal StageAmount(decimal poTotal, decimal percent) =>
        Math.Round(poTotal * percent / 100m, 2);

    private static string NormalizeVatScope(string? rawScope)
    {
        if (string.IsNullOrWhiteSpace(rawScope))
            return "stage";

        var normalized = rawScope.Trim().ToLowerInvariant();
        if (normalized is not ("stage" or "full_po" or "custom"))
            throw new PurchasingConflictException(
                "Phạm vi hóa đơn VAT không hợp lệ (chỉ chấp nhận 'stage', 'full_po' hoặc 'custom').");

        return normalized;
    }

    private static decimal ResolveVatBasePercent(string vatScope, decimal stagePercent, decimal? requestedBasePercent)
    {
        return vatScope switch
        {
            "stage" => stagePercent,
            "full_po" => 100m,
            "custom" => requestedBasePercent is > 0m and <= 100m
                ? requestedBasePercent.Value
                : throw new PurchasingConflictException(
                    "Tỷ lệ cơ sở tính VAT (VatBasePercent) phải lớn hơn 0% và tối đa 100%."),
            _ => throw new PurchasingConflictException(
                "Phạm vi hóa đơn VAT không hợp lệ (chỉ chấp nhận 'stage', 'full_po' hoặc 'custom')."),
        };
    }

    private static decimal? ResolveHeaderVatPercent(PurchaseOrder order, CreatePurchasePaymentRequest request)
    {
        if (request.VatPercent.HasValue)
            return Math.Round(request.VatPercent.Value, 2);

        if (request.VatLines is null && request.VatAmount is null && order.Items.Any(i => i.VatPercent > 0m))
        {
            var distinctRates = order.Items
                .Where(i => i.Ordered > 0m)
                .Select(i => i.VatPercent)
                .Distinct()
                .ToList();
            if (distinctRates.Count == 1)
                return distinctRates[0];
        }

        return null;
    }

    private static (decimal VatAmount, List<PurchasePaymentVatLineDto>? VatLines, decimal MaxPoVatAllowed) ComputeVatAndLimit(
        PurchaseOrder order,
        decimal effectiveVatBasePercent,
        CreatePurchasePaymentRequest request)
    {
        if (request.VatLines is { Count: > 0 })
        {
            var itemsById = order.Items.ToDictionary(i => i.Id);
            var lineReqByItemId = new Dictionary<int, CreatePurchasePaymentVatLineRequest>();

            foreach (var line in request.VatLines)
            {
                if (!itemsById.ContainsKey(line.PoItemId))
                    throw new PurchasingConflictException($"Dòng vật tư PO #{line.PoItemId} không thuộc PO '{order.Code}'.");
                if (line.VatRate is < 0m or > 100m)
                    throw new PurchasingConflictException("Thuế suất VAT từng dòng phải từ 0% đến 100%.");
                if (line.VatAmount is < 0m)
                    throw new PurchasingConflictException("Tiền thuế VAT từng dòng không được âm.");
                if (!lineReqByItemId.TryAdd(line.PoItemId, line))
                    throw new PurchasingConflictException($"Trùng lặp dòng vật tư PO #{line.PoItemId} trong bảng VAT.");
            }

            var vatLines = new List<PurchasePaymentVatLineDto>(order.Items.Count);
            foreach (var item in order.Items)
            {
                lineReqByItemId.TryGetValue(item.Id, out var lineReq);
                var itemTotal = PurchasingMapper.ComputePoLineAmount(item.Ordered, item.PoPrice, item.KgPerUnit);
                var baseAmount = Math.Round(itemTotal * effectiveVatBasePercent / 100m, 2);
                var effectiveRate = lineReq?.VatRate ?? (item.VatPercent > 0m ? item.VatPercent : (request.VatPercent ?? 0m));
                var dtoVatRate = lineReq is not null
                    ? lineReq.VatRate
                    : (item.VatPercent > 0m ? item.VatPercent : (decimal?)null);
                var lineVat = lineReq?.VatAmount.HasValue == true
                    ? Math.Round(lineReq.VatAmount.Value, 2)
                    : Math.Round(baseAmount * effectiveRate / 100m, 2);

                vatLines.Add(new PurchasePaymentVatLineDto(
                    item.Id,
                    item.Name,
                    baseAmount,
                    dtoVatRate,
                    lineVat));
            }

            var computedVat = Math.Round(vatLines.Sum(x => x.VatAmount), 2);
            decimal vatAmount;
            if (request.VatAmount.HasValue)
            {
                if (Math.Abs(request.VatAmount.Value - computedVat) > 1000m)
                    throw new PurchasingConflictException(
                        $"Tiền thuế VAT ({request.VatAmount.Value:N0} đ) chênh lệch quá 1.000 đ so với tổng VAT từng dòng ({computedVat:N0} đ).");
                vatAmount = Math.Round(request.VatAmount.Value, 2);
            }
            else
            {
                vatAmount = computedVat;
            }

            var maxPoVatAllowed = order.Items.Sum(item =>
            {
                lineReqByItemId.TryGetValue(item.Id, out var lr);
                var rate = Math.Max(item.VatPercent, Math.Max(10m, lr?.VatRate ?? request.VatPercent ?? 0m));
                var itemTotal = PurchasingMapper.ComputePoLineAmount(item.Ordered, item.PoPrice, item.KgPerUnit);
                return Math.Round(itemTotal * rate / 100m, 2);
            }) + 1000m;

            return (vatAmount, vatLines, maxPoVatAllowed);
        }

        if (request.VatLines is null
            && request.VatPercent is null
            && request.VatAmount is null
            && order.Items.Any(i => i.VatPercent > 0m))
        {
            var autoVatLines = new List<PurchasePaymentVatLineDto>(order.Items.Count);
            foreach (var item in order.Items.OrderBy(i => i.Id))
            {
                var itemTotal = PurchasingMapper.ComputePoLineAmount(item.Ordered, item.PoPrice, item.KgPerUnit);
                var baseAmount = Math.Round(itemTotal * effectiveVatBasePercent / 100m, 2);
                var lineVat = Math.Round(baseAmount * item.VatPercent / 100m, 2);
                autoVatLines.Add(new PurchasePaymentVatLineDto(
                    item.Id,
                    item.Name,
                    baseAmount,
                    item.VatPercent,
                    lineVat));
            }

            var autoVatAmount = Math.Round(autoVatLines.Sum(x => x.VatAmount), 2);
            var autoMaxPoVatAllowed = order.Items.Sum(item =>
            {
                var itemTotal = PurchasingMapper.ComputePoLineAmount(item.Ordered, item.PoPrice, item.KgPerUnit);
                var rate = Math.Max(10m, item.VatPercent);
                return Math.Round(itemTotal * rate / 100m, 2);
            }) + 1000m;

            return (autoVatAmount, autoVatLines, autoMaxPoVatAllowed);
        }

        var vatBase = Math.Round(order.TotalAmount * effectiveVatBasePercent / 100m, 2);
        var simpleVatAmount = request.VatAmount.HasValue
            ? Math.Round(request.VatAmount.Value, 2)
            : request.VatPercent.HasValue
                ? Math.Round(vatBase * request.VatPercent.Value / 100m, 2)
                : 0m;
        var simpleMaxPoVatAllowed = order.Items.Any(i => i.VatPercent > 0m)
            ? order.Items.Sum(item =>
            {
                var itemTotal = PurchasingMapper.ComputePoLineAmount(item.Ordered, item.PoPrice, item.KgPerUnit);
                var rate = Math.Max(item.VatPercent, Math.Max(10m, request.VatPercent ?? 10m));
                return Math.Round(itemTotal * rate / 100m, 2);
            }) + 1000m
            : Math.Round(order.TotalAmount * Math.Max(10m, request.VatPercent ?? 10m) / 100m, 2) + 1000m;

        return (simpleVatAmount, null, simpleMaxPoVatAllowed);
    }

    private static List<string> GetMissingRequiredDocs(PurchaseOrderInstallment stage)
    {
        List<string> required;
        try
        {
            required = JsonSerializer.Deserialize<List<string>>(stage.RequiredDocTypes) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }

        var uploaded = stage.Documents
            .Select(d => d.DocType)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return required.Where(t => !uploaded.Contains(t)).ToList();
    }

    private async Task<PurchasePayment> FindTrackedAsync(string code, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new PurchasingConflictException("Mã DNTT không hợp lệ.");

        return await db.PurchasePayments
            .FirstOrDefaultAsync(p => p.Code == code.Trim(), ct)
            ?? throw new PurchasingConflictException($"Không tìm thấy DNTT '{code.Trim()}'.");
    }
}
