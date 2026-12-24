using System.Security.Claims;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Warehouse;

public class WmsReportsPriceVisibilityTests
{
    private sealed class StubReportService(WmsMovementSummaryDto summary) : IWmsReportService
    {
        public bool? LastIncludeValues { get; private set; }

        public Task<WmsMovementSummaryDto> GetMovementSummaryAsync(
            DateOnly? dateFrom, DateOnly? dateTo, CancellationToken ct = default)
            => Task.FromResult(summary);

        public Task<IReadOnlyList<WmsStockReportRowDto>> GetStockReportAsync(
            string? projectCode, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WmsStockReportRowDto>>([]);

        public Task<WmsPendingReportDto> GetPendingReportAsync(CancellationToken ct = default)
            => Task.FromResult(new WmsPendingReportDto(0, 0, 0, 0, []));

        public byte[] BuildMovementSummaryWorkbook(WmsMovementSummaryDto s, bool includeValues = true)
        {
            LastIncludeValues = includeValues;
            return [1, 2, 3];
        }

        public byte[] BuildStockReportWorkbook(IReadOnlyList<WmsStockReportRowDto> rows) => [];
        public byte[] BuildPendingReportWorkbook(WmsPendingReportDto report) => [];

        public Task<WmsAccountingSummaryReportDto> GetAccountingSummaryAsync(
            DateOnly? dateFrom, DateOnly? dateTo, CancellationToken ct = default)
            => Task.FromResult(new WmsAccountingSummaryReportDto(dateFrom, dateTo, []));

        public Task<IReadOnlyList<WmsProjectXntSummaryRowDto>> GetProjectXntSummaryAsync(
            DateOnly? dateFrom, DateOnly? dateTo, string? projectCode, string? sourceType, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WmsProjectXntSummaryRowDto>>([]);

        public Task<IReadOnlyList<WmsProjectXntDetailRowDto>> GetProjectXntDetailAsync(
            DateOnly? dateFrom, DateOnly? dateTo, string? projectCode, string? sourceType, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WmsProjectXntDetailRowDto>>([]);

        public Task<IReadOnlyList<WmsCompanyTotalRowDto>> GetCompanyTotalAsync(
            DateOnly? dateFrom, DateOnly? dateTo, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<WmsCompanyTotalRowDto>>([]);

        public byte[] BuildAccountingWorkbook(
            WmsAccountingSummaryReportDto summary,
            IReadOnlyList<WmsProjectXntSummaryRowDto> projectSummary,
            IReadOnlyList<WmsProjectXntDetailRowDto> projectDetail,
            bool includeValues = true,
            IReadOnlyList<WmsCompanyTotalRowDto>? companyTotal = null) => [];
    }

    private static ClaimsPrincipal BuildPrincipal(bool canViewPrices)
    {
        var claims = canViewPrices
            ? new[] { new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission) }
            : Array.Empty<Claim>();
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(true, 125_000_000, 80_500_000)]
    public async Task MovementSummary_masks_values_when_user_cannot_view_prices(
        bool canViewPrices, decimal expectedImportValue, decimal expectedExportValue)
    {
        var stub = new StubReportService(new WmsMovementSummaryDto(12, 125_000_000m, 8, 80_500_000m, 3));
        var controller = new WmsReportsController(stub)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices) }
            }
        };

        var actionResult = await controller.MovementSummary(null, null, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var dto = Assert.IsType<WmsMovementSummaryDto>(ok.Value);

        Assert.Equal(12, dto.ImportCount);
        Assert.Equal(8, dto.ExportCount);
        Assert.Equal(3, dto.TransferCount);
        Assert.Equal(expectedImportValue, dto.ImportValue);
        Assert.Equal(expectedExportValue, dto.ExportValue);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportMovementSummary_passes_price_visibility_to_workbook_builder(bool canViewPrices)
    {
        var stub = new StubReportService(new WmsMovementSummaryDto(5, 50_000_000m, 2, 20_000_000m, 1));
        var controller = new WmsReportsController(stub)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = BuildPrincipal(canViewPrices) }
            }
        };

        var result = await controller.ExportMovementSummary(null, null, CancellationToken.None);
        Assert.IsType<FileContentResult>(result);
        Assert.Equal(canViewPrices, stub.LastIncludeValues);
    }

    [Fact]
    public void BuildMovementSummaryWorkbook_omits_value_rows_when_includeValues_is_false()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var db = new WarehouseDbContext(options);
        var service = new WmsReportService(db);
        var summary = new WmsMovementSummaryDto(10, 100_000m, 4, 40_000m, 2);

        var hiddenBytes = service.BuildMovementSummaryWorkbook(summary, includeValues: false);
        using var hiddenWb = new XLWorkbook(new MemoryStream(hiddenBytes));
        var hiddenSheet = hiddenWb.Worksheet("Nhap xuat");
        var hiddenLabels = hiddenSheet.Column(1).CellsUsed().Skip(1).Select(c => c.GetString()).ToList();

        Assert.Equal(["Số phiếu nhập", "Số phiếu xuất", "Số phiếu chuyển"], hiddenLabels);

        var visibleBytes = service.BuildMovementSummaryWorkbook(summary, includeValues: true);
        using var visibleWb = new XLWorkbook(new MemoryStream(visibleBytes));
        var visibleSheet = visibleWb.Worksheet("Nhap xuat");
        var visibleLabels = visibleSheet.Column(1).CellsUsed().Skip(1).Select(c => c.GetString()).ToList();

        Assert.Equal(
            ["Số phiếu nhập", "Giá trị nhập", "Số phiếu xuất", "Giá trị xuất", "Số phiếu chuyển"],
            visibleLabels);
    }

    [Fact]
    public async Task GetPendingReportAsync_uses_beneficiary_project_code_when_project_code_is_null()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new WarehouseDbContext(options);

        db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-9001",
            TransactionType = TransactionType.Import,
            ApprovalStatus = ApprovalStatus.Pending,
            IsDirectProcurement = false,
            ProjectCode = null,
            BeneficiaryProjectCode = "DA-2026-01",
            CreatedByName = "Nguyễn Văn A",
            CreatedAt = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc)
        });
        await db.SaveChangesAsync();

        var service = new WmsReportService(db);
        var report = await service.GetPendingReportAsync();

        var row = Assert.Single(report.Items);
        Assert.Equal("import", row.Kind);
        Assert.Equal("NK-9001", row.VoucherCode);
        Assert.Equal("DA-2026-01", row.Project);
    }
}
