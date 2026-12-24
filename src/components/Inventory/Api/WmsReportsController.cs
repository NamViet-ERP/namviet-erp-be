using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Api.Controllers.Wms;

[ApiController]
[Route("api/warehouse/reports")]
[Authorize]
public class WmsReportsController(IWmsReportService reports) : ControllerBase
{
    [HttpGet("movement-summary")]
    [RequirePermission("wms.reports.view:all")]
    public async Task<ActionResult<WmsMovementSummaryDto>> MovementSummary(
        [FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, CancellationToken ct)
    {
        var summary = await reports.GetMovementSummaryAsync(dateFrom, dateTo, ct);
        var canViewPrices = PriceVisibility.CanViewPrices(User);
        return Ok(canViewPrices ? summary : summary with { ImportValue = 0m, ExportValue = 0m });
    }

    [HttpGet("stock")]
    [RequirePermission("wms.reports.view:all")]
    public async Task<ActionResult<IReadOnlyList<WmsStockReportRowDto>>> Stock(
        [FromQuery] string? projectCode, CancellationToken ct)
        => Ok(await reports.GetStockReportAsync(projectCode, ct));

    [HttpGet("pending")]
    [RequirePermission("wms.reports.view:all")]
    public async Task<ActionResult<WmsPendingReportDto>> Pending(CancellationToken ct)
        => Ok(await reports.GetPendingReportAsync(ct));

    [HttpGet("export/movement-summary")]
    [RequirePermission("wms.reports.export")]
    public async Task<IActionResult> ExportMovementSummary(
        [FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, CancellationToken ct)
    {
        var summary = await reports.GetMovementSummaryAsync(dateFrom, dateTo, ct);
        var canViewPrices = PriceVisibility.CanViewPrices(User);
        var bytes = reports.BuildMovementSummaryWorkbook(summary, canViewPrices);
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "bao-cao-nhap-xuat.xlsx");
    }

    [HttpGet("export/stock")]
    [RequirePermission("wms.reports.export")]
    public async Task<IActionResult> ExportStock([FromQuery] string? projectCode, CancellationToken ct)
    {
        var rows = await reports.GetStockReportAsync(projectCode, ct);
        var bytes = reports.BuildStockReportWorkbook(rows);
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "bao-cao-ton-kho.xlsx");
    }

    [HttpGet("export/pending")]
    [RequirePermission("wms.reports.export")]
    public async Task<IActionResult> ExportPending(CancellationToken ct)
    {
        var report = await reports.GetPendingReportAsync(ct);
        var bytes = reports.BuildPendingReportWorkbook(report);
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "bao-cao-cho-duyet.xlsx");
    }

    [HttpGet("accounting-summary")]
    [RequirePermission("wms.reports.view:all")]
    public async Task<ActionResult<WmsAccountingSummaryReportDto>> AccountingSummary(
        [FromQuery] DateOnly? dateFrom, [FromQuery] DateOnly? dateTo, CancellationToken ct)
    {
        var report = await reports.GetAccountingSummaryAsync(dateFrom, dateTo, ct);
        if (PriceVisibility.CanViewPrices(User))
            return Ok(report);

        var masked = report.Rows.Select(r => r with
        {
            OpeningValue = 0m,
            ImportValue = 0m,
            ExportValue = 0m,
            ClosingValue = 0m,
        }).ToList();
        return Ok(report with { Rows = masked });
    }

    [HttpGet("project-summary")]
    [RequirePermission("wms.reports.view:all")]
    public async Task<ActionResult<IReadOnlyList<WmsProjectXntSummaryRowDto>>> ProjectSummary(
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        [FromQuery] string? projectCode,
        [FromQuery] string? sourceType,
        CancellationToken ct)
    {
        var rows = await reports.GetProjectXntSummaryAsync(dateFrom, dateTo, projectCode, sourceType, ct);
        if (PriceVisibility.CanViewPrices(User))
            return Ok(rows);

        return Ok(rows.Select(r => r with
        {
            OpeningValue = 0m,
            ImportValue = 0m,
            ExportValue = 0m,
            ClosingValue = 0m,
        }).ToList());
    }

    [HttpGet("project-detail")]
    [RequirePermission("wms.reports.view:all")]
    public async Task<ActionResult<IReadOnlyList<WmsProjectXntDetailRowDto>>> ProjectDetail(
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        [FromQuery] string? projectCode,
        [FromQuery] string? sourceType,
        CancellationToken ct)
    {
        var rows = await reports.GetProjectXntDetailAsync(dateFrom, dateTo, projectCode, sourceType, ct);
        if (PriceVisibility.CanViewPrices(User))
            return Ok(rows);

        return Ok(rows.Select(r => r with
        {
            ImportUnitPrice = 0m,
            ImportAmount = 0m,
            ExportUnitPrice = 0m,
            ExportAmount = 0m,
        }).ToList());
    }

    [HttpGet("company-total")]
    [RequirePermission("wms.reports.view:all")]
    public async Task<ActionResult<IReadOnlyList<WmsCompanyTotalRowDto>>> CompanyTotal(
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        CancellationToken ct)
    {
        var rows = await reports.GetCompanyTotalAsync(dateFrom, dateTo, ct);
        if (PriceVisibility.CanViewPrices(User))
            return Ok(rows);

        return Ok(rows.Select(r => r with
        {
            GeneralValue = 0m,
            ProjectValue = 0m,
            FactoryValue = 0m,
            TotalValue = 0m,
        }).ToList());
    }

    [HttpGet("export/accounting-workbook")]
    [RequirePermission("wms.reports.export")]
    public async Task<IActionResult> ExportAccountingWorkbook(
        [FromQuery] DateOnly? dateFrom,
        [FromQuery] DateOnly? dateTo,
        [FromQuery] string? projectCode,
        [FromQuery] string? sourceType,
        CancellationToken ct)
    {
        var summary = await reports.GetAccountingSummaryAsync(dateFrom, dateTo, ct);
        var projectSummary = await reports.GetProjectXntSummaryAsync(dateFrom, dateTo, projectCode, sourceType, ct);
        var projectDetail = await reports.GetProjectXntDetailAsync(dateFrom, dateTo, projectCode, sourceType, ct);
        var companyTotal = await reports.GetCompanyTotalAsync(dateFrom, dateTo, ct);
        var canViewPrices = PriceVisibility.CanViewPrices(User);
        var bytes = reports.BuildAccountingWorkbook(
            summary, projectSummary, projectDetail, canViewPrices, companyTotal);
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "bao-cao-xuat-nhap-ton-ke-toan.xlsx");
    }
}
