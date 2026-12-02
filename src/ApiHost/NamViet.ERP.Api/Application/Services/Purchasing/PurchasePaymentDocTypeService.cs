using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public interface IPurchasePaymentDocTypeService
{
    Task<IReadOnlyList<PurchasePaymentDocTypeDto>> ListAsync(
        bool activeOnly = false,
        string? search = null,
        CancellationToken ct = default);

    Task<PurchasePaymentDocTypeDto?> GetByIdAsync(int id, CancellationToken ct = default);

    Task<PurchasePaymentDocTypeDto> CreateAsync(
        CreatePurchasePaymentDocTypeRequest request,
        CancellationToken ct = default);

    Task<PurchasePaymentDocTypeDto?> UpdateAsync(
        int id,
        UpdatePurchasePaymentDocTypeRequest request,
        CancellationToken ct = default);

    Task<bool> DeleteAsync(int id, CancellationToken ct = default);
}

public sealed class PurchasePaymentDocTypeService(WarehouseDbContext db) : IPurchasePaymentDocTypeService
{
    private const int MaxCodeLength = 50;
    private const int MaxNameLength = 150;
    private const int MaxDescriptionLength = 500;
    private static readonly DateTime SeededTimestamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task<IReadOnlyList<PurchasePaymentDocTypeDto>> ListAsync(
        bool activeOnly = false,
        string? search = null,
        CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);

        var query = db.PurchasePaymentDocTypes.AsNoTracking();

        if (activeOnly)
            query = query.Where(d => d.IsActive);

        var q = VietnameseTextSearch.Fold(search);
        if (q.Length > 0)
        {
            query = query.Where(d =>
                VietnameseTextSearch.Fold(d.Code).Contains(q)
                || VietnameseTextSearch.Fold(d.Name).Contains(q)
                || VietnameseTextSearch.Fold(d.Description).Contains(q));
        }

        var items = await query
            .OrderBy(d => d.SortOrder)
            .ThenBy(d => d.Name)
            .ToListAsync(ct);

        return items.Select(ToDto).ToList();
    }

    public async Task<PurchasePaymentDocTypeDto?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);

        var entity = await db.PurchasePaymentDocTypes.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == id, ct);

        return entity is null ? null : ToDto(entity);
    }

    public async Task<PurchasePaymentDocTypeDto> CreateAsync(
        CreatePurchasePaymentDocTypeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnsureSeededAsync(ct);

        var (name, description) = ValidateNameAndDescription(request.Name, request.Description);
        var code = ResolveCode(request.Code, name);

        var exists = await db.PurchasePaymentDocTypes
            .AnyAsync(d => d.Code == code, ct);
        if (exists)
            throw new PurchasingConflictException($"Mã loại chứng từ '{code}' đã tồn tại.");

        var sortOrder = request.SortOrder
            ?? ((await db.PurchasePaymentDocTypes
                .Select(d => (int?)d.SortOrder)
                .MaxAsync(ct) ?? 0) + 1);

        var now = DateTime.UtcNow;
        var entity = new PurchasePaymentDocType
        {
            Code = code,
            Name = name,
            Description = description,
            SortOrder = sortOrder,
            IsActive = request.IsActive,
            IsSystem = false,
            CreatedAt = now,
            UpdatedAt = now,
        };

        db.PurchasePaymentDocTypes.Add(entity);
        await db.SaveChangesAsync(ct);

        return ToDto(entity);
    }

    public async Task<PurchasePaymentDocTypeDto?> UpdateAsync(
        int id,
        UpdatePurchasePaymentDocTypeRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnsureSeededAsync(ct);

        var (name, description) = ValidateNameAndDescription(request.Name, request.Description);

        var entity = await db.PurchasePaymentDocTypes
            .FirstOrDefaultAsync(d => d.Id == id, ct);
        if (entity is null)
            return null;

        entity.Name = name;
        entity.Description = description;
        if (request.SortOrder.HasValue)
            entity.SortOrder = request.SortOrder.Value;
        entity.IsActive = request.IsActive;
        entity.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);

        return ToDto(entity);
    }

    public async Task<bool> DeleteAsync(int id, CancellationToken ct = default)
    {
        await EnsureSeededAsync(ct);

        var entity = await db.PurchasePaymentDocTypes
            .FirstOrDefaultAsync(d => d.Id == id, ct);
        if (entity is null)
            return false;

        if (entity.IsSystem)
        {
            throw new PurchasingConflictException(
                $"Loại chứng từ mặc định '{entity.Name}' ({entity.Code}) không thể xóa. Vui lòng chuyển sang trạng thái 'Ngừng dùng'.");
        }

        var usedInDocuments = await db.PurchaseOrderInstallmentDocuments
            .AnyAsync(d => d.DocType.ToUpper() == entity.Code, ct);

        if (!usedInDocuments)
        {
            var installmentDocLists = await db.PurchaseOrderInstallments
                .AsNoTracking()
                .Select(i => i.RequiredDocTypes)
                .ToListAsync(ct);

            var usedInInstallments = installmentDocLists.Any(json =>
                DeserializeRequiredDocTypes(json)
                    .Contains(entity.Code, StringComparer.OrdinalIgnoreCase));

            if (usedInInstallments)
            {
                throw new PurchasingConflictException(
                    $"Loại chứng từ '{entity.Name}' ({entity.Code}) đang được cấu hình trong đợt thanh toán PO, không thể xóa. Vui lòng chuyển sang trạng thái 'Ngừng dùng'.");
            }
        }
        else
        {
            throw new PurchasingConflictException(
                $"Loại chứng từ '{entity.Name}' ({entity.Code}) đã có chứng từ đính kèm trên đơn mua hàng, không thể xóa. Vui lòng chuyển sang trạng thái 'Ngừng dùng'.");
        }

        db.PurchasePaymentDocTypes.Remove(entity);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task EnsureSeededAsync(CancellationToken ct)
    {
        if (await db.PurchasePaymentDocTypes.AnyAsync(ct))
            return;

        db.PurchasePaymentDocTypes.AddRange(CreateBuiltInDefaults());
        await db.SaveChangesAsync(ct);
    }

    private static PurchasePaymentDocType[] CreateBuiltInDefaults() =>
    [
        new() { Code = "CO", Name = "C/O", Description = "Giấy chứng nhận xuất xứ (Certificate of Origin)", SortOrder = 1, IsActive = true, IsSystem = true, CreatedAt = SeededTimestamp, UpdatedAt = SeededTimestamp },
        new() { Code = "CQ", Name = "C/Q", Description = "Giấy chứng nhận chất lượng (Certificate of Quality)", SortOrder = 2, IsActive = true, IsSystem = true, CreatedAt = SeededTimestamp, UpdatedAt = SeededTimestamp },
        new() { Code = "DNTT", Name = "Đề nghị thanh toán", Description = "Phiếu đề nghị thanh toán", SortOrder = 3, IsActive = true, IsSystem = true, CreatedAt = SeededTimestamp, UpdatedAt = SeededTimestamp },
        new() { Code = "CONTRACT", Name = "Hợp đồng", Description = "Hợp đồng mua bán / nguyên tắc", SortOrder = 4, IsActive = true, IsSystem = true, CreatedAt = SeededTimestamp, UpdatedAt = SeededTimestamp },
        new() { Code = "INVOICE", Name = "Hóa đơn", Description = "Hóa đơn tài chính / VAT", SortOrder = 5, IsActive = true, IsSystem = true, CreatedAt = SeededTimestamp, UpdatedAt = SeededTimestamp },
        new() { Code = "BBNT", Name = "Biên bản nghiệm thu", Description = "Biên bản nghiệm thu hoàn thành / chất lượng", SortOrder = 6, IsActive = true, IsSystem = true, CreatedAt = SeededTimestamp, UpdatedAt = SeededTimestamp },
        new() { Code = "BBGH", Name = "Biên bản giao hàng", Description = "Biên bản giao nhận hàng hóa", SortOrder = 7, IsActive = true, IsSystem = true, CreatedAt = SeededTimestamp, UpdatedAt = SeededTimestamp },
        new() { Code = "OTHER", Name = "Khác", Description = "Chứng từ khác", SortOrder = 8, IsActive = true, IsSystem = true, CreatedAt = SeededTimestamp, UpdatedAt = SeededTimestamp },
    ];

    private static (string Name, string? Description) ValidateNameAndDescription(string? rawName, string? rawDescription)
    {
        var name = rawName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(name))
            throw new DomainRuleException("Tên loại chứng từ là bắt buộc.");
        if (name.Length > MaxNameLength)
            throw new DomainRuleException($"Tên loại chứng từ tối đa {MaxNameLength} ký tự.");

        var description = string.IsNullOrWhiteSpace(rawDescription) ? null : rawDescription.Trim();
        if (description is { Length: > MaxDescriptionLength })
            throw new DomainRuleException($"Mô tả loại chứng từ tối đa {MaxDescriptionLength} ký tự.");

        return (name, description);
    }

    private static string ResolveCode(string? rawCode, string name)
    {
        var isExplicit = !string.IsNullOrWhiteSpace(rawCode);
        var normalized = NormalizeToCode(isExplicit ? rawCode! : name);

        if (string.IsNullOrEmpty(normalized))
        {
            throw new DomainRuleException(isExplicit
                ? "Mã loại chứng từ chỉ được chứa chữ cái không dấu, số, dấu gạch dưới (_) hoặc gạch nối (-)."
                : "Không thể tự động tạo mã từ tên loại chứng từ; vui lòng nhập mã hợp lệ.");
        }

        if (normalized.Length > MaxCodeLength)
        {
            if (isExplicit)
                throw new DomainRuleException($"Mã loại chứng từ tối đa {MaxCodeLength} ký tự.");

            normalized = normalized[..MaxCodeLength].Trim('_', '-');
            if (string.IsNullOrEmpty(normalized))
                throw new DomainRuleException("Không thể tự động tạo mã từ tên loại chứng từ; vui lòng nhập mã hợp lệ.");
        }

        return normalized;
    }

    private static string NormalizeToCode(string value)
    {
        var folded = VietnameseTextSearch.Fold(value).ToUpperInvariant();
        if (string.IsNullOrEmpty(folded))
            return string.Empty;

        var sb = new StringBuilder(folded.Length);
        var lastWasUnderscore = false;

        foreach (var ch in folded)
        {
            var isAlphaNum = (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9');
            if (isAlphaNum || ch == '-')
            {
                sb.Append(ch);
                lastWasUnderscore = false;
            }
            else if (!lastWasUnderscore)
            {
                sb.Append('_');
                lastWasUnderscore = true;
            }
        }

        return sb.ToString().Trim('_', '-');
    }

    private static List<string> DeserializeRequiredDocTypes(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static PurchasePaymentDocTypeDto ToDto(PurchasePaymentDocType entity) => new(
        entity.Id,
        entity.Code,
        entity.Name,
        entity.Description,
        entity.SortOrder,
        entity.IsActive,
        entity.IsSystem,
        entity.CreatedAt,
        entity.UpdatedAt);
}
