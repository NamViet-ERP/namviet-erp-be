using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Application.Services.Purchasing;

public interface IPoInstallmentSettingsService
{
    Task<PoInstallmentSettingsDto> GetAsync(CancellationToken ct = default);

    Task<PoInstallmentSettingsDto> UpdateAsync(
        UpdatePoInstallmentSettingsRequest request,
        CancellationToken ct = default);
}

/// <summary>
/// Cấu hình số đợt thanh toán tối đa của PO lưu trong wms_settings dưới khóa po_installment_settings.
/// Chưa có dòng nào thì trả mặc định trong memory — tuyệt đối không tự seed DB khi GET.
/// </summary>
public sealed class PoInstallmentSettingsService(
    WarehouseDbContext db,
    ICurrentUser currentUser) : IPoInstallmentSettingsService
{
    public const int MinAllowed = 1;
    public const int MaxAllowed = 20;
    public const int DefaultMax = 4;

    public static readonly PoInstallmentSettingsDto Defaults = new(
        MaxInstallments: DefaultMax,
        MinAllowed: MinAllowed,
        MaxAllowed: MaxAllowed,
        UpdatedAt: null,
        UpdatedBy: null);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<PoInstallmentSettingsDto> GetAsync(CancellationToken ct = default)
    {
        var row = await db.WmsSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == WmsSettingsKeys.PoInstallmentSettings, ct);

        if (row is null || string.IsNullOrWhiteSpace(row.Value))
            return Defaults;

        try
        {
            var parsed = JsonSerializer.Deserialize<PoInstallmentSettingsDto>(row.Value, JsonOptions);
            if (parsed is null)
                return Defaults;

            return new PoInstallmentSettingsDto(
                MaxInstallments: Math.Clamp(parsed.MaxInstallments, MinAllowed, MaxAllowed),
                MinAllowed: MinAllowed,
                MaxAllowed: MaxAllowed,
                UpdatedAt: parsed.UpdatedAt,
                UpdatedBy: parsed.UpdatedBy);
        }
        catch (JsonException)
        {
            return Defaults;
        }
    }

    public async Task<PoInstallmentSettingsDto> UpdateAsync(
        UpdatePoInstallmentSettingsRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.MaxInstallments is < MinAllowed or > MaxAllowed)
            throw new DomainRuleException("Số đợt thanh toán tối đa phải từ 1 đến 20.");

        var now = DateTime.UtcNow;
        var updatedBy = !string.IsNullOrWhiteSpace(currentUser.Name)
            ? currentUser.Name
            : !string.IsNullOrWhiteSpace(currentUser.Email)
                ? currentUser.Email
                : "Quản trị";

        var value = new PoInstallmentSettingsDto(
            MaxInstallments: request.MaxInstallments,
            MinAllowed: MinAllowed,
            MaxAllowed: MaxAllowed,
            UpdatedAt: now,
            UpdatedBy: updatedBy);

        var serialized = JsonSerializer.Serialize(value, JsonOptions);
        var row = await db.WmsSettings
            .FirstOrDefaultAsync(s => s.Key == WmsSettingsKeys.PoInstallmentSettings, ct);

        if (row is null)
        {
            db.WmsSettings.Add(new WmsSetting
            {
                Key = WmsSettingsKeys.PoInstallmentSettings,
                Value = serialized,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        else
        {
            row.Value = serialized;
            row.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return value;
    }
}
