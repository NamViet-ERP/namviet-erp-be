using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Modules.Warehouse.Application.Helpers;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface IMaterialSortOrderService
{
    Task<MaterialSortOrderSettingsDto> GetSettingsAsync(CancellationToken ct = default);
    Task<MaterialSortOrderSettingsDto> UpdateSettingsAsync(UpdateMaterialSortOrderRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<MaterialSortOrderPrefixSuggestionDto>> ScanPrefixesAsync(CancellationToken ct = default);
    Task<MaterialSortOrderPlan> GetSortPlanAsync(CancellationToken ct = default);
}

/// <summary>
/// Cấu hình thứ tự sắp xếp vật tư toàn hệ thống theo tiền tố mã vật tư, lưu trong wms_settings.
/// Chưa có dòng nào thì trả danh sách rỗng trong memory — không tự seed DB khi GET.
/// </summary>
public sealed class MaterialSortOrderService(
    WarehouseDbContext db,
    ICurrentUser? currentUser = null) : IMaterialSortOrderService
{
    private const int MaxRules = 200;
    private const int MaxPrefixLength = 50;
    private const int MaxLabelLength = 150;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly MaterialSortOrderSettingsDto EmptySettings = new([], null, null);

    public async Task<MaterialSortOrderSettingsDto> GetSettingsAsync(CancellationToken ct = default)
    {
        var row = await db.WmsSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == WmsSettingsKeys.MaterialSortOrder, ct);

        if (row is null || string.IsNullOrWhiteSpace(row.Value))
            return EmptySettings;

        try
        {
            var parsed = JsonSerializer.Deserialize<MaterialSortOrderSettingsDto>(row.Value, JsonOptions);
            if (parsed is null)
                return EmptySettings;

            var rules = (parsed.Rules ?? [])
                .Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Prefix))
                .OrderBy(r => r.SortOrder)
                .ToList();

            return new MaterialSortOrderSettingsDto(rules, parsed.UpdatedAt, parsed.UpdatedBy);
        }
        catch (JsonException)
        {
            return EmptySettings;
        }
    }

    public async Task<MaterialSortOrderSettingsDto> UpdateSettingsAsync(
        UpdateMaterialSortOrderRequest request,
        CancellationToken ct = default)
    {
        if (request is null || request.Rules is null)
            throw new DomainRuleException("Danh sách quy tắc sắp xếp vật tư không được để trống.");

        if (request.Rules.Count > MaxRules)
            throw new DomainRuleException($"Chỉ cho phép tối đa {MaxRules} quy tắc tiền tố sắp xếp.");

        var normalized = new List<MaterialSortOrderRuleDto>(request.Rules.Count);
        var seenPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var idx = 0; idx < request.Rules.Count; idx++)
        {
            var rule = request.Rules[idx]
                ?? throw new DomainRuleException("Quy tắc sắp xếp không hợp lệ.");

            var prefix = (rule.Prefix ?? string.Empty).Trim().ToUpperInvariant();
            if (prefix.Length == 0 || prefix.Length > MaxPrefixLength)
                throw new DomainRuleException($"Tiền tố mã vật tư phải có từ 1 đến {MaxPrefixLength} ký tự.");

            var label = (rule.Label ?? string.Empty).Trim();
            if (label.Length == 0 || label.Length > MaxLabelLength)
                throw new DomainRuleException($"Tên nhóm cho tiền tố '{prefix}' phải có từ 1 đến {MaxLabelLength} ký tự.");

            if (!seenPrefixes.Add(prefix))
                throw new DomainRuleException($"Tiền tố '{prefix}' bị trùng lặp.");

            normalized.Add(new MaterialSortOrderRuleDto(
                Prefix: prefix,
                Label: label,
                SortOrder: idx + 1,
                IsActive: rule.IsActive));
        }

        var now = DateTime.UtcNow;
        var updatedBy = !string.IsNullOrWhiteSpace(currentUser?.Name)
            ? currentUser.Name
            : !string.IsNullOrWhiteSpace(currentUser?.Email)
                ? currentUser.Email
                : "Quản trị";

        var value = new MaterialSortOrderSettingsDto(
            Rules: normalized,
            UpdatedAt: now,
            UpdatedBy: updatedBy);

        var serialized = JsonSerializer.Serialize(value, JsonOptions);
        var row = await db.WmsSettings
            .FirstOrDefaultAsync(s => s.Key == WmsSettingsKeys.MaterialSortOrder, ct);

        if (row is null)
        {
            db.WmsSettings.Add(new WmsSetting
            {
                Key = WmsSettingsKeys.MaterialSortOrder,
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

    public async Task<IReadOnlyList<MaterialSortOrderPrefixSuggestionDto>> ScanPrefixesAsync(
        CancellationToken ct = default)
    {
        var settings = await GetSettingsAsync(ct);
        var configuredPrefixes = settings.Rules
            .Select(r => r.Prefix.Trim().ToUpperInvariant())
            .Where(p => p.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var materials = await db.Materials.AsNoTracking()
            .Where(m => m.DeletedAt == null && m.IsActive)
            .Select(m => new { m.MaterialCode, m.CategoryId })
            .ToListAsync(ct);

        if (materials.Count == 0)
            return [];

        var categoriesById = await db.MaterialCategories.AsNoTracking()
            .ToDictionaryAsync(c => c.Id, ct);

        var groups = new Dictionary<string, List<(string Code, int CategoryId)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var material in materials)
        {
            var prefix = ExtractCandidatePrefix(material.MaterialCode);
            if (prefix is null)
                continue;

            if (!groups.TryGetValue(prefix, out var bucket))
            {
                bucket = [];
                groups[prefix] = bucket;
            }
            bucket.Add((material.MaterialCode.Trim(), material.CategoryId));
        }

        var suggestions = new List<MaterialSortOrderPrefixSuggestionDto>(groups.Count);
        foreach (var (prefix, items) in groups)
        {
            var sampleCodes = items
                .Select(x => x.Code)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, NaturalStringComparer.OrdinalIgnoreCase)
                .Take(3)
                .ToList();

            var labelCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (!categoriesById.TryGetValue(item.CategoryId, out var leaf))
                    continue;

                var path = MaterialCategoryHelper.BuildPath(leaf, categoriesById);
                var candidateLabel = !string.IsNullOrWhiteSpace(path.NhomVatTu)
                    ? path.NhomVatTu
                    : path.DanhMuc;

                if (!string.IsNullOrWhiteSpace(candidateLabel))
                    labelCounts[candidateLabel] = labelCounts.GetValueOrDefault(candidateLabel) + 1;
            }

            var suggestedLabel = labelCounts.Count == 0
                ? null
                : labelCounts
                    .OrderByDescending(kv => kv.Value)
                    .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                    .First()
                    .Key;

            suggestions.Add(new MaterialSortOrderPrefixSuggestionDto(
                Prefix: prefix,
                MaterialCount: items.Count,
                SampleCodes: sampleCodes,
                SuggestedLabel: suggestedLabel,
                AlreadyConfigured: configuredPrefixes.Contains(prefix)));
        }

        return suggestions
            .OrderBy(s => s.AlreadyConfigured)
            .ThenByDescending(s => s.MaterialCount)
            .ThenBy(s => s.Prefix, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<MaterialSortOrderPlan> GetSortPlanAsync(CancellationToken ct = default)
    {
        var settings = await GetSettingsAsync(ct);
        if (settings.Rules.Count == 0)
            return MaterialSortOrderPlan.Empty;

        return new MaterialSortOrderPlan(settings.Rules.Select(r =>
            new MaterialSortOrderRule(r.Prefix, r.Label, r.SortOrder, r.IsActive)));
    }

    internal static string? ExtractCandidatePrefix(string? materialCode)
    {
        if (string.IsNullOrWhiteSpace(materialCode))
            return null;

        var code = materialCode.Trim().ToUpperInvariant();
        var dashIdx = code.IndexOf('-');
        if (dashIdx > 0)
        {
            var firstSegment = code[..dashIdx].Trim();
            if (firstSegment.Length > 0)
                return firstSegment.Length <= MaxPrefixLength ? firstSegment : firstSegment[..MaxPrefixLength];
        }

        var letterLen = 0;
        while (letterLen < code.Length && char.IsLetter(code[letterLen]))
            letterLen++;

        if (letterLen > 0)
            return letterLen <= MaxPrefixLength ? code[..letterLen] : code[..MaxPrefixLength];

        return code.Length <= 10 ? code : null;
    }
}
