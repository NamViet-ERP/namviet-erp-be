namespace NamViet.ERP.Api.Application.Dtos.Wms;

public record ProjectImportRowPreviewDto(
    int RowNumber,
    string ProjectCode,
    string ProjectName,
    string? ClientName,
    string? Stage,
    string? PmName,
    string StartDate,       // yyyy-MM-dd
    string? EndDate,        // yyyy-MM-dd
    decimal MaterialBudget,
    string? Note,
    bool IsValid,
    bool IsExisting,
    string? Error);

public record ProjectImportPreviewResponseDto(
    IReadOnlyList<string> AvailableSheets,
    string SelectedSheet,
    int TotalRows,
    int ValidRows,
    int ExistingRows,
    int ErrorRows,
    IReadOnlyList<ProjectImportRowPreviewDto> Rows);

public record ProjectImportResultDto(
    int ImportedCount,
    int UpdatedCount,
    int SkippedCount,
    IReadOnlyList<string> Errors);
