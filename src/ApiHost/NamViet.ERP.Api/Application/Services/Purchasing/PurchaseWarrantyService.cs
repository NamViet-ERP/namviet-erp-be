using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Services.Storage;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.SharedKernel.Time;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public interface IPurchaseWarrantyService
{
    Task<IReadOnlyList<PurchaseWarrantyDto>> ListAsync(
        string? projectCode,
        string? materialCode,
        int? supplierId,
        string? status,
        string? search,
        CancellationToken ct = default);

    Task<PurchaseWarrantyDetailDto?> GetByIdAsync(Guid id, CancellationToken ct = default);

    Task<PurchaseWarrantyDetailDto?> UpdateAsync(
        Guid id,
        UpdatePurchaseWarrantyRequest request,
        CancellationToken ct = default);

    Task<IReadOnlyList<PurchaseWarrantyClaimListDto>> ListClaimsAsync(
        string? kind,
        string? status,
        string? search,
        CancellationToken ct = default);

    Task<PurchaseWarrantyClaimDto> CreateClaimAsync(
        Guid warrantyId,
        CreatePurchaseWarrantyClaimRequest request,
        CancellationToken ct = default);

    Task<PurchaseWarrantyClaimDto?> SubmitClaimAsync(Guid claimId, CancellationToken ct = default);

    Task<PurchaseWarrantyClaimDto?> UpdateClaimProgressAsync(
        Guid claimId,
        UpdatePurchaseWarrantyClaimProgressRequest request,
        CancellationToken ct = default);

    Task<PurchaseWarrantyClaimDto?> CloseClaimAsync(
        Guid claimId,
        ClosePurchaseWarrantyClaimRequest request,
        CancellationToken ct = default);

    Task<PurchaseWarrantyClaimAttachmentDto?> UploadClaimAttachmentAsync(
        Guid claimId,
        string fileName,
        string contentType,
        long sizeBytes,
        Stream content,
        CancellationToken ct = default);

    Task<(string FileName, string ContentType, string StorageKey)?> GetClaimAttachmentFileAsync(
        Guid claimId,
        Guid attachmentId,
        CancellationToken ct = default);

    Task<bool> DeleteClaimAttachmentAsync(
        Guid claimId,
        Guid attachmentId,
        CancellationToken ct = default);

    Task<SupplierWarrantySummaryDto> GetSupplierWarrantySummaryAsync(
        int supplierId,
        CancellationToken ct = default);

    Task<(string FileName, string StorageKey)?> GetEvidenceFileAsync(
        Guid warrantyId,
        Guid attachmentId,
        CancellationToken ct = default);

    /// <summary>Upsert BH sau khi duyệt nhập kho gắn PO.</summary>
    Task UpsertFromApprovedImportAsync(WarehouseTransaction import, CancellationToken ct = default);

    /// <summary>Gỡ/hủy BH tự động tạo từ phiếu nhập bị hủy duyệt nếu chưa phát sinh claim.</summary>
    Task RevertFromUnapprovedImportAsync(WarehouseTransaction import, CancellationToken ct = default);

    /// <summary>Đồng bộ BH từ dòng PO đã nhận hàng + đã set số tháng BH.</summary>
    Task<SyncPurchaseWarrantiesResult> SyncFromReceivedPoLinesAsync(CancellationToken ct = default);
}

public sealed class PurchaseWarrantyService(
    WarehouseDbContext db,
    ICurrentUser currentUser,
    IFileStorage? fileStorage = null) : IPurchaseWarrantyService
{
    private const long MaxClaimAttachmentBytes = 15L * 1024 * 1024;

    private static readonly HashSet<string> AllowedClaimAttachmentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".pdf", ".mp4", ".doc", ".docx", ".xls", ".xlsx",
    };

    private static readonly HashSet<string> OpenClaimStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        PurchaseWarrantyClaimStatuses.Draft,
        PurchaseWarrantyClaimStatuses.Submitted,
        PurchaseWarrantyClaimStatuses.InProgress,
    };

    private static readonly HashSet<string> ProgressTargetStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        PurchaseWarrantyClaimStatuses.Submitted,
        PurchaseWarrantyClaimStatuses.InProgress,
    };
    public async Task<IReadOnlyList<PurchaseWarrantyDto>> ListAsync(
        string? projectCode,
        string? materialCode,
        int? supplierId,
        string? status,
        string? search,
        CancellationToken ct = default)
    {
        var today = VietnamClock.Today;
        var expiringCutoff = today.AddDays(30);
        var query = db.PurchaseWarranties.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(projectCode))
            query = query.Where(w => w.ProjectCode == projectCode.Trim());
        if (!string.IsNullOrWhiteSpace(materialCode))
            query = query.Where(w => w.MaterialCode == materialCode.Trim());
        if (supplierId is int sid)
            query = query.Where(w => w.SupplierId == sid);
        if (!string.IsNullOrWhiteSpace(status))
        {
            var st = status.Trim().ToLowerInvariant();
            query = st switch
            {
                PurchaseWarrantyStatuses.Void =>
                    query.Where(w => w.Status == PurchaseWarrantyStatuses.Void),
                PurchaseWarrantyStatuses.PendingAnchor =>
                    query.Where(w => w.Status == PurchaseWarrantyStatuses.PendingAnchor && w.WarrantyEndDate == null),
                PurchaseWarrantyStatuses.Expired =>
                    query.Where(w => w.Status != PurchaseWarrantyStatuses.Void
                                     && w.WarrantyEndDate != null
                                     && w.WarrantyEndDate < today),
                "expiring_soon" =>
                    query.Where(w => w.Status != PurchaseWarrantyStatuses.Void
                                     && w.WarrantyEndDate != null
                                     && w.WarrantyEndDate >= today
                                     && w.WarrantyEndDate <= expiringCutoff),
                PurchaseWarrantyStatuses.Active =>
                    query.Where(w => w.Status != PurchaseWarrantyStatuses.Void
                                     && w.WarrantyEndDate != null
                                     && w.WarrantyEndDate >= today),
                _ => query.Where(w => w.Status == st),
            };
        }
        var q = VietnameseTextSearch.Fold(search);
        if (q.Length > 0)
        {
            query = query.Where(w =>
                VietnameseTextSearch.Fold(w.Code).Contains(q)
                || VietnameseTextSearch.Fold(w.PoCode).Contains(q)
                || VietnameseTextSearch.Fold(w.MaterialName).Contains(q)
                || VietnameseTextSearch.Fold(w.MaterialCode).Contains(q)
                || VietnameseTextSearch.Fold(w.SupplierName).Contains(q)
                || VietnameseTextSearch.Fold(w.ProjectCode).Contains(q));
        }

        var rows = await query
            .OrderByDescending(w => w.WarrantyEndDate)
            .ThenBy(w => w.Code)
            .Select(w => new
            {
                w.Id,
                w.Code,
                w.PoCode,
                w.PoItemId,
                w.ProjectCode,
                w.PlanCode,
                w.SupplierId,
                w.SupplierName,
                w.MaterialCode,
                w.MaterialName,
                w.Unit,
                w.Quantity,
                w.WarrantyMonths,
                w.AnchorType,
                w.DeliveryDate,
                w.AcceptanceDate,
                w.WarrantyEndDate,
                w.Status,
                w.ImportTicketCode,
                ClaimCount = w.Claims.Count(),
                w.CreatedAt,
            })
            .Take(500)
            .ToListAsync(ct);

        return rows.Select(w =>
        {
            var statusResolved = ResolveListStatus(w.Status, w.WarrantyEndDate, today);
            int? daysRemaining = w.WarrantyEndDate is DateOnly end ? end.DayNumber - today.DayNumber : null;
            var isExpiringSoon = statusResolved == PurchaseWarrantyStatuses.Active && daysRemaining is >= 0 and <= 30;
            return new PurchaseWarrantyDto(
                w.Id, w.Code, w.PoCode, w.PoItemId, w.ProjectCode, w.PlanCode,
                w.SupplierId, w.SupplierName, w.MaterialCode, w.MaterialName, w.Unit,
                w.Quantity, w.WarrantyMonths, w.AnchorType, w.DeliveryDate, w.AcceptanceDate,
                w.WarrantyEndDate, statusResolved, w.ImportTicketCode, w.ClaimCount, w.CreatedAt,
                daysRemaining, isExpiringSoon);
        }).ToList();
    }

    public async Task<IReadOnlyList<PurchaseWarrantyClaimListDto>> ListClaimsAsync(
        string? kind,
        string? status,
        string? search,
        CancellationToken ct = default)
    {
        var today = VietnamClock.Today;
        var query = db.PurchaseWarrantyClaims
            .AsNoTracking()
            .Include(c => c.Warranty)
            .Include(c => c.Attachments)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(kind))
        {
            var k = kind.Trim().ToLowerInvariant();
            query = query.Where(c => c.Kind == k);
        }
        if (!string.IsNullOrWhiteSpace(status))
        {
            var st = status.Trim().ToLowerInvariant();
            query = query.Where(c => c.Status == st);
        }
        var q = VietnameseTextSearch.Fold(search);
        if (q.Length > 0)
        {
            query = query.Where(c =>
                VietnameseTextSearch.Fold(c.TicketCode).Contains(q)
                || VietnameseTextSearch.Fold(c.Reason).Contains(q)
                || (c.Warranty != null && (
                    VietnameseTextSearch.Fold(c.Warranty.Code).Contains(q)
                    || VietnameseTextSearch.Fold(c.Warranty.PoCode).Contains(q)
                    || VietnameseTextSearch.Fold(c.Warranty.MaterialName).Contains(q)
                    || VietnameseTextSearch.Fold(c.Warranty.MaterialCode).Contains(q)
                    || VietnameseTextSearch.Fold(c.Warranty.SupplierName).Contains(q)
                    || VietnameseTextSearch.Fold(c.Warranty.ProjectCode).Contains(q))));
        }

        var rows = await query
            .OrderByDescending(c => c.CreatedAt)
            .Take(500)
            .ToListAsync(ct);

        return rows.Select(c =>
        {
            var w = c.Warranty;
            var warrantyStatus = w is null
                ? ""
                : ResolveListStatus(w.Status, w.WarrantyEndDate, today);
            var isOverdueReturn = IsClaimOverdueReturn(c, today);
            var attachments = MapAttachments(c);
            return new PurchaseWarrantyClaimListDto(
                c.Id, c.TicketCode, c.WarrantyId, c.Kind, c.Status, c.Reason, c.Note,
                c.DefectType, c.Severity, c.CreatedById, c.CreatedByName,
                c.SubmittedAt, c.ClosedAt, c.CreatedAt, c.ServiceRating, c.ServiceNote,
                w?.Code ?? "", w?.PoCode ?? "", w?.ProjectCode, w?.SupplierName,
                w?.MaterialCode, w?.MaterialName ?? "", w?.WarrantyEndDate, warrantyStatus,
                c.AffectedQuantity, c.SerialNumber, c.SentToSupplierDate, c.SupplierContact,
                c.ExpectedReturnDate, c.Resolution, c.ResolutionNote, isOverdueReturn, attachments);
        }).ToList();
    }

    public async Task<PurchaseWarrantyDetailDto?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        var w = await db.PurchaseWarranties
            .AsNoTracking()
            .Include(x => x.Claims)
                .ThenInclude(c => c.Attachments)
            .FirstOrDefaultAsync(x => x.Id == id, ct);
        if (w is null) return null;

        w.Recalculate(VietnamClock.Today);
        return await ToDetailDtoAsync(w, ct);
    }

    public async Task<PurchaseWarrantyDetailDto?> UpdateAsync(
        Guid id,
        UpdatePurchaseWarrantyRequest request,
        CancellationToken ct = default)
    {
        var w = await db.PurchaseWarranties
            .Include(x => x.Claims)
                .ThenInclude(c => c.Attachments)
            .FirstOrDefaultAsync(x => x.Id == id, ct);
        if (w is null) return null;

        if (request.WarrantyMonths is int months)
        {
            if (months < 0 || months > 120)
                throw new PurchasingConflictException("Thời hạn bảo hành phải từ 0 đến 120 tháng.");
            w.WarrantyMonths = months;
        }

        if (!string.IsNullOrWhiteSpace(request.AnchorType))
        {
            var anchor = request.AnchorType.Trim().ToLowerInvariant();
            if (!PurchaseWarrantyAnchorTypes.Allowed.Contains(anchor))
                throw new PurchasingConflictException("Mốc BH phải là delivery hoặc acceptance.");
            w.AnchorType = anchor;
        }

        if (request.AcceptanceDate is DateOnly acceptance)
            w.AcceptanceDate = acceptance;
        if (request.DeliveryDate is DateOnly delivery)
            w.DeliveryDate = delivery;

        w.Recalculate(VietnamClock.Today);
        w.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return await ToDetailDtoAsync(w, ct);
    }

    public async Task<(string FileName, string StorageKey)?> GetEvidenceFileAsync(
        Guid warrantyId,
        Guid attachmentId,
        CancellationToken ct = default)
    {
        var w = await db.PurchaseWarranties.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == warrantyId, ct);
        if (w is null) return null;

        var tickets = await ResolveEvidenceTicketCodesAsync(w, ct);
        if (tickets.Count == 0) return null;

        var attachment = await db.WarehouseTransactionAttachments.AsNoTracking()
            .FirstOrDefaultAsync(
                a => a.Id == attachmentId && tickets.Contains(a.TicketCode),
                ct);
        if (attachment is null) return null;
        if (!IsWarrantyEvidenceKind(attachment.Kind)) return null;

        return (attachment.FileName, attachment.StorageKey);
    }

    public async Task<PurchaseWarrantyClaimDto> CreateClaimAsync(
        Guid warrantyId,
        CreatePurchaseWarrantyClaimRequest request,
        CancellationToken ct = default)
    {
        var w = await db.PurchaseWarranties.FirstOrDefaultAsync(x => x.Id == warrantyId, ct)
            ?? throw new PurchasingConflictException("Không tìm thấy hồ sơ bảo hành.");

        var reason = (request.Reason ?? string.Empty).Trim();
        if (reason.Length < 3)
            throw new PurchasingConflictException("Vui lòng nhập nguyên nhân (tối thiểu 3 ký tự).");

        w.Recalculate(VietnamClock.Today);
        if (w.Status == PurchaseWarrantyStatuses.Void)
            throw new PurchasingConflictException("Hồ sơ bảo hành đã hủy - không tạo phiếu.");

        var kind = NormalizeKind(request.Kind);
        var defectType = NormalizeOptional(request.DefectType, PurchaseWarrantyDefectTypes.Allowed, "Loại lỗi");
        var severity = NormalizeOptional(request.Severity, PurchaseWarrantySeverities.Allowed, "Mức độ");
        var resolution = NormalizeOptional(request.Resolution, PurchaseWarrantyResolutions.Allowed, "Phương án xử lý");
        if (kind == PurchaseWarrantyClaimKinds.Complaint)
        {
            if (defectType is null)
                throw new PurchasingConflictException("Phiếu khiếu nại cần chọn loại lỗi.");
            if (severity is null)
                throw new PurchasingConflictException("Phiếu khiếu nại cần chọn mức độ.");
        }

        if (request.AffectedQuantity is decimal affectedQty)
        {
            if (affectedQty <= 0 || affectedQty > w.Quantity)
                throw new PurchasingConflictException($"Số lượng lỗi phải lớn hơn 0 và không vượt quá số lượng bảo hành ({w.Quantity}).");
        }

        var seq = await db.PurchaseWarrantyClaims.IgnoreQueryFilters().CountAsync(ct) + 1;
        var claim = new PurchaseWarrantyClaim
        {
            TicketCode = PurchaseWarrantyClaim.GenerateTicketCode(seq, kind),
            WarrantyId = w.Id,
            Kind = kind,
            Reason = reason,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            DefectType = kind == PurchaseWarrantyClaimKinds.Complaint ? defectType : null,
            Severity = kind == PurchaseWarrantyClaimKinds.Complaint ? severity : null,
            AffectedQuantity = request.AffectedQuantity,
            SerialNumber = string.IsNullOrWhiteSpace(request.SerialNumber) ? null : request.SerialNumber.Trim(),
            SentToSupplierDate = request.SentToSupplierDate,
            SupplierContact = string.IsNullOrWhiteSpace(request.SupplierContact) ? null : request.SupplierContact.Trim(),
            ExpectedReturnDate = request.ExpectedReturnDate,
            Resolution = resolution,
            CreatedById = CreatedByResolver.ResolveId(currentUser) ?? Guid.Empty,
            CreatedByName = CreatedByResolver.Resolve(currentUser),
            Status = PurchaseWarrantyClaimStatuses.Draft,
        };

        if (request.Submit)
        {
            claim.Status = PurchaseWarrantyClaimStatuses.Submitted;
            claim.SubmittedAt = DateTime.UtcNow;
        }

        db.PurchaseWarrantyClaims.Add(claim);
        await db.SaveChangesAsync(ct);
        return ToClaimDto(claim, VietnamClock.Today);
    }

    public async Task<PurchaseWarrantyClaimDto?> SubmitClaimAsync(Guid claimId, CancellationToken ct = default)
    {
        var claim = await db.PurchaseWarrantyClaims
            .Include(c => c.Attachments)
            .FirstOrDefaultAsync(c => c.Id == claimId, ct);
        if (claim is null) return null;
        if (!string.Equals(claim.Status, PurchaseWarrantyClaimStatuses.Draft, StringComparison.OrdinalIgnoreCase))
            throw new PurchasingConflictException("Chỉ gửi phiếu ở trạng thái nháp.");
        claim.Status = PurchaseWarrantyClaimStatuses.Submitted;
        claim.SubmittedAt = DateTime.UtcNow;
        claim.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return ToClaimDto(claim, VietnamClock.Today);
    }

    public async Task<PurchaseWarrantyClaimDto?> UpdateClaimProgressAsync(
        Guid claimId,
        UpdatePurchaseWarrantyClaimProgressRequest request,
        CancellationToken ct = default)
    {
        var claim = await db.PurchaseWarrantyClaims
            .Include(c => c.Warranty)
            .Include(c => c.Attachments)
            .FirstOrDefaultAsync(c => c.Id == claimId, ct);
        if (claim is null) return null;

        if (!OpenClaimStatuses.Contains(claim.Status))
            throw new PurchasingConflictException("Chỉ cập nhật tiến độ cho phiếu đang mở (nháp, đã gửi hoặc đang xử lý).");

        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            var nextStatus = request.Status.Trim().ToLowerInvariant();
            if (!ProgressTargetStatuses.Contains(nextStatus))
                throw new PurchasingConflictException("Trạng thái cập nhật chỉ chấp nhận submitted hoặc in_progress.");

            if (string.Equals(claim.Status, PurchaseWarrantyClaimStatuses.Draft, StringComparison.OrdinalIgnoreCase))
                claim.SubmittedAt ??= DateTime.UtcNow;

            claim.Status = nextStatus;
        }

        if (request.AffectedQuantity is decimal affectedQty)
        {
            if (affectedQty <= 0)
                throw new PurchasingConflictException("Số lượng lỗi phải lớn hơn 0.");
            if (claim.Warranty is not null && affectedQty > claim.Warranty.Quantity)
                throw new PurchasingConflictException($"Số lượng lỗi không được vượt quá số lượng bảo hành ({claim.Warranty.Quantity}).");
            claim.AffectedQuantity = affectedQty;
        }

        if (request.SerialNumber is not null)
            claim.SerialNumber = string.IsNullOrWhiteSpace(request.SerialNumber) ? null : request.SerialNumber.Trim();

        if (request.SentToSupplierDate is not null)
            claim.SentToSupplierDate = request.SentToSupplierDate;

        if (request.SupplierContact is not null)
            claim.SupplierContact = string.IsNullOrWhiteSpace(request.SupplierContact) ? null : request.SupplierContact.Trim();

        if (request.ExpectedReturnDate is not null)
            claim.ExpectedReturnDate = request.ExpectedReturnDate;

        if (request.Resolution is not null)
            claim.Resolution = NormalizeOptional(request.Resolution, PurchaseWarrantyResolutions.Allowed, "Phương án xử lý");

        if (request.ResolutionNote is not null)
            claim.ResolutionNote = string.IsNullOrWhiteSpace(request.ResolutionNote) ? null : request.ResolutionNote.Trim();

        claim.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return ToClaimDto(claim, VietnamClock.Today);
    }

    public async Task<PurchaseWarrantyClaimDto?> CloseClaimAsync(
        Guid claimId,
        ClosePurchaseWarrantyClaimRequest request,
        CancellationToken ct = default)
    {
        var claim = await db.PurchaseWarrantyClaims
            .Include(c => c.Attachments)
            .FirstOrDefaultAsync(c => c.Id == claimId, ct);
        if (claim is null) return null;
        if (!string.Equals(claim.Status, PurchaseWarrantyClaimStatuses.Submitted, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(claim.Status, PurchaseWarrantyClaimStatuses.InProgress, StringComparison.OrdinalIgnoreCase))
        {
            throw new PurchasingConflictException("Chỉ đóng phiếu đã gửi hoặc đang xử lý.");
        }
        if (request.ServiceRating is < 1 or > 5)
            throw new PurchasingConflictException("Đánh giá dịch vụ BH phải từ 1 đến 5.");

        claim.ServiceRating = request.ServiceRating;
        claim.ServiceNote = string.IsNullOrWhiteSpace(request.ServiceNote)
            ? null
            : request.ServiceNote.Trim();
        claim.Status = PurchaseWarrantyClaimStatuses.Closed;
        claim.ClosedAt = DateTime.UtcNow;
        claim.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return ToClaimDto(claim, VietnamClock.Today);
    }

    public async Task<PurchaseWarrantyClaimAttachmentDto?> UploadClaimAttachmentAsync(
        Guid claimId,
        string fileName,
        string contentType,
        long sizeBytes,
        Stream content,
        CancellationToken ct = default)
    {
        var claim = await db.PurchaseWarrantyClaims.FirstOrDefaultAsync(c => c.Id == claimId, ct);
        if (claim is null) return null;

        if (sizeBytes <= 0 || sizeBytes > MaxClaimAttachmentBytes)
            throw new PurchasingConflictException("Kích thước tệp đính kèm phải lớn hơn 0 và không vượt quá 15MB.");

        var safeFileName = Path.GetFileName(fileName ?? string.Empty).Trim();
        var ext = Path.GetExtension(safeFileName).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(safeFileName) || !AllowedClaimAttachmentExtensions.Contains(ext))
            throw new PurchasingConflictException("Định dạng tệp không được hỗ trợ. Chỉ chấp nhận: jpg, jpeg, png, webp, pdf, mp4, doc, docx, xls, xlsx.");

        if (fileStorage is null)
            throw new InvalidOperationException("IFileStorage chưa được cấu hình cho PurchaseWarrantyService.");

        var normalizedContentType = string.IsNullOrWhiteSpace(contentType)
            ? StoredFileStream.GuessContentType(safeFileName)
            : contentType.Trim();
        var relativePath = $"purchasing/warranty-claims/{claim.TicketCode}/{Guid.NewGuid():N}{ext}";
        var stored = await fileStorage.SaveAsync(content, relativePath, normalizedContentType, ct);

        var attachment = new PurchaseWarrantyClaimAttachment
        {
            ClaimId = claim.Id,
            FileName = safeFileName,
            ContentType = normalizedContentType,
            SizeBytes = stored.Size > 0 ? stored.Size : sizeBytes,
            StorageKey = stored.StorageKey,
            UploadedByName = currentUser.IsAuthenticated ? (currentUser.Name ?? "-") : "-",
            UploadedAt = DateTime.UtcNow,
        };

        db.PurchaseWarrantyClaimAttachments.Add(attachment);
        claim.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return ToAttachmentDto(attachment);
    }

    public async Task<(string FileName, string ContentType, string StorageKey)?> GetClaimAttachmentFileAsync(
        Guid claimId,
        Guid attachmentId,
        CancellationToken ct = default)
    {
        var att = await db.PurchaseWarrantyClaimAttachments
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.ClaimId == claimId && a.Id == attachmentId, ct);
        if (att is null) return null;
        return (att.FileName, att.ContentType, att.StorageKey);
    }

    public async Task<bool> DeleteClaimAttachmentAsync(
        Guid claimId,
        Guid attachmentId,
        CancellationToken ct = default)
    {
        var att = await db.PurchaseWarrantyClaimAttachments
            .FirstOrDefaultAsync(a => a.ClaimId == claimId && a.Id == attachmentId, ct);
        if (att is null) return false;

        var now = DateTime.UtcNow;
        att.DeletedAt = now;
        att.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<SupplierWarrantySummaryDto> GetSupplierWarrantySummaryAsync(
        int supplierId,
        CancellationToken ct = default)
    {
        var today = VietnamClock.Today;
        var expiringCutoff = today.AddDays(30);

        var warranties = await db.PurchaseWarranties
            .AsNoTracking()
            .Include(w => w.Claims)
            .Where(w => w.SupplierId == supplierId && w.Status != PurchaseWarrantyStatuses.Void)
            .ToListAsync(ct);

        var totalWarranties = warranties.Count;
        var activeWarranties = warranties.Count(w => w.WarrantyEndDate is DateOnly end && end >= today);
        var expiringSoonWarranties = warranties.Count(w => w.WarrantyEndDate is DateOnly end && end >= today && end <= expiringCutoff);

        var allClaims = warranties
            .SelectMany(w => w.Claims)
            .Where(c => c.DeletedAt == null)
            .ToList();

        var totalClaims = allClaims.Count;
        var openClaims = allClaims.Count(c => OpenClaimStatuses.Contains(c.Status));
        var ratedClaims = allClaims.Where(c => c.ServiceRating.HasValue).ToList();
        var ratedClaimsCount = ratedClaims.Count;
        decimal? avgServiceRating = ratedClaimsCount > 0
            ? Math.Round((decimal)ratedClaims.Average(c => c.ServiceRating!.Value), 2)
            : null;

        return new SupplierWarrantySummaryDto(
            supplierId,
            totalWarranties,
            activeWarranties,
            expiringSoonWarranties,
            totalClaims,
            openClaims,
            avgServiceRating,
            ratedClaimsCount);
    }

    public async Task UpsertFromApprovedImportAsync(WarehouseTransaction import, CancellationToken ct = default)
    {
        var poCode = import.ReferenceCode?.Trim();
        if (string.IsNullOrWhiteSpace(poCode))
            return;

        var order = await db.PurchaseOrders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Code == poCode, ct);
        if (order is null) return;

        var poItemIds = order.Items
            .Where(i => i.WarrantyMonths > 0)
            .Select(i => i.Id)
            .ToList();
        if (poItemIds.Count == 0)
            return;

        var existingByPoItemId = await db.PurchaseWarranties
            .Where(w => poItemIds.Contains(w.PoItemId))
            .ToDictionaryAsync(w => w.PoItemId, ct);

        var baseSeq = await db.PurchaseWarranties.IgnoreQueryFilters().CountAsync(ct);
        var createdCount = 0;

        var deliveryDate = VietnamClock.Today;
        var today = deliveryDate;

        foreach (var item in import.Items)
        {
            var poItem = MatchPoItem(order.Items, item);
            if (poItem is null || poItem.WarrantyMonths <= 0)
                continue;

            var qty = item.Quantity;
            if (qty <= 0) continue;

            if (!existingByPoItemId.TryGetValue(poItem.Id, out var existing))
            {
                createdCount++;
                existing = new PurchaseWarranty
                {
                    Code = PurchaseWarranty.GenerateCode(baseSeq + createdCount),
                    PoCode = order.Code,
                    PoItemId = poItem.Id,
                    ProjectCode = order.ProjectCode,
                    PlanCode = order.PlanCode,
                    SupplierId = order.SupplierId,
                    SupplierName = order.SupplierNameSnapshot ?? order.Supplier?.SupplierName,
                    MaterialCode = poItem.MaterialCode ?? poItem.Sku,
                    MaterialName = poItem.Name,
                    Unit = poItem.Unit ?? string.Empty,
                    Quantity = qty,
                    WarrantyMonths = poItem.WarrantyMonths,
                    AnchorType = NormalizeAnchor(poItem.WarrantyAnchorType),
                    DeliveryDate = deliveryDate,
                    ImportTicketCode = import.TicketCode,
                };
                db.PurchaseWarranties.Add(existing);
                existingByPoItemId[poItem.Id] = existing;
            }
            else
            {
                existing.Quantity = Math.Max(existing.Quantity, poItem.Received);
                existing.DeliveryDate ??= deliveryDate;
                existing.WarrantyMonths = poItem.WarrantyMonths > 0
                    ? poItem.WarrantyMonths
                    : existing.WarrantyMonths;
                existing.AnchorType = NormalizeAnchor(poItem.WarrantyAnchorType);
                existing.ImportTicketCode ??= import.TicketCode;
                existing.UpdatedAt = DateTime.UtcNow;
            }

            existing.Recalculate(today);
        }

        // Caller (import approve transaction) persists.
    }

    public async Task RevertFromUnapprovedImportAsync(WarehouseTransaction import, CancellationToken ct = default)
    {
        var poCode = import.ReferenceCode?.Trim();
        if (string.IsNullOrWhiteSpace(poCode))
            return;

        var order = await db.PurchaseOrders
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Code == poCode, ct);
        if (order is null) return;

        var affectedPoItemIds = import.Items
            .Select(line => MatchPoItem(order.Items, line)?.Id)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        var warranties = await db.PurchaseWarranties
            .Include(w => w.Claims)
            .Where(w => w.PoCode == poCode
                        && (w.ImportTicketCode == import.TicketCode || affectedPoItemIds.Contains(w.PoItemId)))
            .ToListAsync(ct);

        var now = DateTime.UtcNow;
        foreach (var w in warranties)
        {
            var poItem = order.Items.FirstOrDefault(i => i.Id == w.PoItemId);
            var remainingReceived = poItem?.Received ?? 0m;
            var hasClaims = w.Claims.Any(c => c.DeletedAt == null);

            if (remainingReceived > 0)
            {
                w.Quantity = remainingReceived;
                if (string.Equals(w.ImportTicketCode, import.TicketCode, StringComparison.OrdinalIgnoreCase))
                    w.ImportTicketCode = null;
                w.UpdatedAt = now;
            }
            else if (!hasClaims)
            {
                w.Status = PurchaseWarrantyStatuses.Void;
                w.DeletedAt = now;
                w.UpdatedAt = now;
            }
        }
    }

    public async Task<SyncPurchaseWarrantiesResult> SyncFromReceivedPoLinesAsync(CancellationToken ct = default)
    {
        var today = VietnamClock.Today;
        var lines = await db.PurchaseOrderItems
            .AsNoTracking()
            .Include(i => i.PurchaseOrder)
            .Where(i => i.WarrantyMonths > 0 && i.Received > 0 && i.PurchaseOrder != null)
            .ToListAsync(ct);

        if (lines.Count == 0)
            return new SyncPurchaseWarrantiesResult(0, 0);

        var poItemIds = lines.Select(i => i.Id).Distinct().ToList();
        var existingByPoItemId = await db.PurchaseWarranties
            .Where(w => poItemIds.Contains(w.PoItemId))
            .ToDictionaryAsync(w => w.PoItemId, ct);

        var baseSeq = await db.PurchaseWarranties.IgnoreQueryFilters().CountAsync(ct);
        var created = 0;
        var updated = 0;

        foreach (var poItem in lines)
        {
            var order = poItem.PurchaseOrder!;
            existingByPoItemId.TryGetValue(poItem.Id, out var existing);

            var sourceTimestamp = order.PlacedAt ?? order.CreatedAt;
            var utcTimestamp = sourceTimestamp.Kind == DateTimeKind.Utc
                ? sourceTimestamp
                : DateTime.SpecifyKind(sourceTimestamp, DateTimeKind.Utc);
            var deliveryDate = poItem.ExpectedDeliveryDate
                ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utcTimestamp, VietnamClock.TimeZone));

            if (existing is null)
            {
                var seq = baseSeq + (++created);
                existing = new PurchaseWarranty
                {
                    Code = PurchaseWarranty.GenerateCode(seq),
                    PoCode = order.Code,
                    PoItemId = poItem.Id,
                    ProjectCode = order.ProjectCode,
                    PlanCode = order.PlanCode,
                    SupplierId = order.SupplierId,
                    SupplierName = order.SupplierNameSnapshot,
                    MaterialCode = poItem.MaterialCode ?? poItem.Sku,
                    MaterialName = poItem.Name,
                    Unit = poItem.Unit ?? string.Empty,
                    Quantity = poItem.Received,
                    WarrantyMonths = poItem.WarrantyMonths,
                    AnchorType = NormalizeAnchor(poItem.WarrantyAnchorType),
                    DeliveryDate = deliveryDate,
                };
                existing.Recalculate(today);
                db.PurchaseWarranties.Add(existing);
                existingByPoItemId[poItem.Id] = existing;
            }
            else
            {
                existing.Quantity = poItem.Received;
                existing.WarrantyMonths = poItem.WarrantyMonths;
                existing.AnchorType = NormalizeAnchor(poItem.WarrantyAnchorType);
                existing.DeliveryDate ??= deliveryDate;
                existing.Recalculate(today);
                existing.UpdatedAt = DateTime.UtcNow;
                updated++;
            }
        }

        if (created + updated > 0)
            await db.SaveChangesAsync(ct);

        return new SyncPurchaseWarrantiesResult(created, updated);
    }

    private static string ResolveListStatus(string status, DateOnly? end, DateOnly today)
    {
        if (string.Equals(status, PurchaseWarrantyStatuses.Void, StringComparison.OrdinalIgnoreCase))
            return status;
        if (end is DateOnly e && e < today)
            return PurchaseWarrantyStatuses.Expired;
        return status;
    }

    private static string NormalizeAnchor(string? anchor) =>
        PurchaseWarrantyAnchorTypes.Allowed.Contains(anchor ?? "")
            ? anchor!.Trim().ToLowerInvariant()
            : PurchaseWarrantyAnchorTypes.Delivery;

    private static PurchaseOrderItem? MatchPoItem(
        IEnumerable<PurchaseOrderItem> items,
        WarehouseTransactionItem importLine)
    {
        const string prefix = PurchaseOrderReceiptService.PoItemNotePrefix;
        if (!string.IsNullOrWhiteSpace(importLine.Notes)
            && importLine.Notes.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(importLine.Notes[prefix.Length..], out var poItemId))
        {
            return items.FirstOrDefault(i => i.Id == poItemId);
        }

        var code = importLine.MaterialCode?.Trim() ?? "";
        if (!string.IsNullOrEmpty(code))
        {
            return items.FirstOrDefault(i =>
                (!string.IsNullOrWhiteSpace(i.MaterialCode)
                    && string.Equals(i.MaterialCode.Trim(), code, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(i.Sku)
                    && string.Equals(i.Sku.Trim(), code, StringComparison.OrdinalIgnoreCase)));
        }

        return null;
    }

    private async Task<PurchaseWarrantyDetailDto> ToDetailDtoAsync(PurchaseWarranty w, CancellationToken ct)
    {
        var today = VietnamClock.Today;
        var evidence = await LoadEvidenceAsync(w, ct);
        int? daysRemaining = w.WarrantyEndDate is DateOnly end ? end.DayNumber - today.DayNumber : null;
        var isExpiringSoon = string.Equals(w.Status, PurchaseWarrantyStatuses.Active, StringComparison.OrdinalIgnoreCase)
            && daysRemaining is >= 0 and <= 30;
        return new PurchaseWarrantyDetailDto(
            w.Id, w.Code, w.PoCode, w.PoItemId, w.ProjectCode, w.PlanCode,
            w.SupplierId, w.SupplierName, w.MaterialCode, w.MaterialName, w.Unit,
            w.Quantity, w.WarrantyMonths, w.AnchorType, w.DeliveryDate, w.AcceptanceDate,
            w.WarrantyEndDate, w.Status, w.ImportTicketCode, w.CreatedAt,
            w.Claims
                .Where(c => c.DeletedAt == null)
                .OrderByDescending(c => c.CreatedAt)
                .Select(c => ToClaimDto(c, today))
                .ToList(),
            evidence,
            daysRemaining,
            isExpiringSoon);
    }

    private async Task<IReadOnlyList<PurchaseWarrantyEvidenceDto>> LoadEvidenceAsync(
        PurchaseWarranty w,
        CancellationToken ct)
    {
        var tickets = await ResolveEvidenceTicketCodesAsync(w, ct);
        if (tickets.Count == 0) return [];

        var rows = await db.WarehouseTransactionAttachments.AsNoTracking()
            .Where(a => tickets.Contains(a.TicketCode) && (a.Kind == "nameplate" || a.Kind == "photo"))
            .OrderBy(a => a.Kind)
            .ThenBy(a => a.UploadedAt)
            .ToListAsync(ct);

        return rows
            .Select(a => new PurchaseWarrantyEvidenceDto(a.Id, a.Kind, a.FileName, a.UploadedAt))
            .ToList();
    }

    private async Task<List<string>> ResolveEvidenceTicketCodesAsync(PurchaseWarranty w, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(w.ImportTicketCode))
            return [w.ImportTicketCode];

        var poCode = w.PoCode;
        if (string.IsNullOrWhiteSpace(poCode)) return [];

        var ticket = await db.WarehouseTransactions.AsNoTracking()
            .Where(t => t.TransactionType == TransactionType.Import
                        && t.ReferenceCode == poCode
                        && (t.ApprovalStatus == ApprovalStatus.Approved
                            || t.WarehouseApprovalStatus == WarehouseKeeperApprovalStatus.Approved))
            .OrderByDescending(t => t.ApprovedAt ?? t.UpdatedAt)
            .Select(t => t.TicketCode)
            .FirstOrDefaultAsync(ct);

        return string.IsNullOrWhiteSpace(ticket) ? [] : [ticket];
    }

    private static bool IsWarrantyEvidenceKind(string kind) =>
        string.Equals(kind, "nameplate", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "photo", StringComparison.OrdinalIgnoreCase);

    private static bool IsClaimOverdueReturn(PurchaseWarrantyClaim c, DateOnly today) =>
        OpenClaimStatuses.Contains(c.Status)
        && c.ExpectedReturnDate is DateOnly expected
        && expected < today;

    private static IReadOnlyList<PurchaseWarrantyClaimAttachmentDto> MapAttachments(PurchaseWarrantyClaim c) =>
        c.Attachments
            .Where(a => a.DeletedAt == null)
            .OrderByDescending(a => a.UploadedAt)
            .Select(ToAttachmentDto)
            .ToList();

    private static PurchaseWarrantyClaimAttachmentDto ToAttachmentDto(PurchaseWarrantyClaimAttachment a) => new(
        a.Id, a.ClaimId, a.FileName, a.ContentType, a.SizeBytes, a.UploadedByName, a.UploadedAt);

    private static PurchaseWarrantyClaimDto ToClaimDto(PurchaseWarrantyClaim c, DateOnly today) => new(
        c.Id, c.TicketCode, c.WarrantyId, c.Status, c.Reason, c.Note,
        c.CreatedById, c.CreatedByName, c.SubmittedAt, c.ClosedAt, c.CreatedAt,
        c.ServiceRating, c.ServiceNote, c.Kind, c.DefectType, c.Severity,
        c.AffectedQuantity, c.SerialNumber, c.SentToSupplierDate, c.SupplierContact,
        c.ExpectedReturnDate, c.Resolution, c.ResolutionNote,
        IsClaimOverdueReturn(c, today),
        MapAttachments(c));

    private static string NormalizeKind(string? kind)
    {
        var value = string.IsNullOrWhiteSpace(kind)
            ? PurchaseWarrantyClaimKinds.Warranty
            : kind.Trim().ToLowerInvariant();
        if (!PurchaseWarrantyClaimKinds.Allowed.Contains(value))
            throw new PurchasingConflictException("Loại phiếu phải là warranty hoặc complaint.");
        return value;
    }

    private static string? NormalizeOptional(string? value, HashSet<string> allowed, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var trimmed = value.Trim().ToLowerInvariant();
        if (!allowed.Contains(trimmed))
            throw new PurchasingConflictException($"{label} không hợp lệ.");
        return trimmed;
    }
}
