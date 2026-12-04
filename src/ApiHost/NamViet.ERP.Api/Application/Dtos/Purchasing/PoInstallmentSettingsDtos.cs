namespace NamViet.ERP.Api.Application.Dtos.Purchasing;

public record PoInstallmentSettingsDto(
    int MaxInstallments,
    int MinAllowed,
    int MaxAllowed,
    DateTime? UpdatedAt,
    string? UpdatedBy);

public record UpdatePoInstallmentSettingsRequest(int MaxInstallments);
