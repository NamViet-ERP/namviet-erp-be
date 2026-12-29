namespace NamViet.ERP.Api.Application.Dtos.Wms;

public record MaterialSortOrderRuleDto(
    string Prefix,
    string Label,
    int SortOrder,
    bool IsActive = true);

public record MaterialSortOrderSettingsDto(
    IReadOnlyList<MaterialSortOrderRuleDto> Rules,
    DateTime? UpdatedAt,
    string? UpdatedBy);

public record UpdateMaterialSortOrderRequest(
    IReadOnlyList<MaterialSortOrderRuleDto> Rules);

public record MaterialSortOrderPrefixSuggestionDto(
    string Prefix,
    int MaterialCount,
    IReadOnlyList<string> SampleCodes,
    string? SuggestedLabel,
    bool AlreadyConfigured);
