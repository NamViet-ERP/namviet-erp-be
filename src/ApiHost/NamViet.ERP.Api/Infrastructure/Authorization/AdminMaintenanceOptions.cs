namespace NamViet.ERP.Api.Infrastructure.Authorization;

public sealed class AdminMaintenanceOptions
{
    public const string SectionName = "AdminMaintenance";
    public bool EnableClearAll { get; set; } = true;
}
