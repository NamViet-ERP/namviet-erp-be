using System.Reflection;
using System.Security.Claims;
using ClosedXML.Excel;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Wms;

public sealed class WmsProjectAccessScopeTests
{
    [Fact]
    public async Task ImportsController_EnforcesProjectScopeAcrossListExportGetByIdSubmitApproveUnapproveDelete()
    {
        using var ctx = new WmsVoucherTestContext();
        ctx.Db.Projects.Add(new Project
        {
            ProjectCode = "DA-OTHER",
            ProjectName = "Dự án Khác",
            PmName = "PM Khác",
            StartDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = ProjectStatus.Active,
        });
        await ctx.Db.SaveChangesAsync();

        var assignedImport = await ctx.Imports.CreateAsync(new CreateImportDto(
            "", "20/12/2026", "NCC A", "PO-A", 1000m, "draft", "pending", "", "",
            [WmsVoucherTestContext.ImportLine(2m)], "Keeper", "", WmsWarehouseIds.General, false, "DA-TEST"));

        var unassignedImport = await ctx.Imports.CreateAsync(new CreateImportDto(
            "", "20/12/2026", "NCC B", "PO-B", 1000m, "draft", "pending", "", "",
            [WmsVoucherTestContext.ImportLine(3m)], "Keeper", "", WmsWarehouseIds.General, false, "DA-OTHER"));

        var unassignedApproved = await ctx.Imports.CreateAsync(new CreateImportDto(
            "", "20/12/2026", "NCC C", "PO-C", 1000m, "pending", "pending", "", "",
            [WmsVoucherTestContext.ImportLine(1m)], "Keeper", "", WmsWarehouseIds.General, false, "DA-OTHER"));
        await ctx.SeedImportApprovalEvidenceAsync(unassignedApproved.Id);
        await ctx.Imports.ApproveAsync(unassignedApproved.Id);

        var keeperId = Guid.NewGuid();
        ctx.Db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
        {
            ProjectCode = "DA-TEST",
            UserId = keeperId,
            DisplayName = "Thủ kho A",
        });
        await ctx.Db.SaveChangesAsync();

        var scopedUser = new FakeCurrentUser
        {
            Id = keeperId,
            Roles = ["Custom_Keeper"],
            Permissions =
            [
                "wms.imports.view:all",
                "wms.imports.create",
                "wms.imports.update",
                "wms.imports.approve",
                "wms.imports.unapprove",
                "wms.imports.cancel_pending",
            ],
        };
        var ctrl = new ImportsController(
            ctx.Imports,
            new ImportExcelService(ctx.Db),
            new WmsVoucherExcelExportService(),
            new CreateImportValidator(),
            new FakeFileStorage(),
            new ProjectWarehouseAccessService(ctx.Db, scopedUser),
            ctx.Db,
            scopedUser)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        // List shows only DA-TEST
        var listRes = Assert.IsType<OkObjectResult>((await ctrl.List(null, null, CancellationToken.None)).Result);
        var list = Assert.IsType<List<ImportDto>>(listRes.Value);
        Assert.Single(list);
        Assert.Equal(assignedImport.Id, list[0].Id);

        // ExportExcel excludes DA-OTHER
        var exportFile = Assert.IsType<FileContentResult>(
            await ctrl.ExportExcel(null, null, status: "all", ct: CancellationToken.None));
        using (var wb = new XLWorkbook(new MemoryStream(exportFile.FileContents)))
        {
            Assert.Single(wb.Worksheet(1).RowsUsed()); // header only
        }

        // GetById / Submit / Approve / Unapprove / Delete -> 403 on DA-OTHER
        Assert.Equal(403, Assert.IsType<ObjectResult>((await ctrl.GetById(unassignedImport.Id, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await ctrl.Submit(unassignedImport.Id, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await ctrl.Approve(unassignedImport.Id, null, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await ctrl.Unapprove(unassignedApproved.Id, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await ctrl.Delete(unassignedImport.Id, CancellationToken.None)).StatusCode);

        // Assigned DA-TEST succeeds
        Assert.IsType<OkObjectResult>((await ctrl.GetById(assignedImport.Id, CancellationToken.None)).Result);
        Assert.IsType<OkObjectResult>((await ctrl.Submit(assignedImport.Id, CancellationToken.None)).Result);
        await ctx.SeedImportApprovalEvidenceAsync(assignedImport.Id);
        Assert.IsType<OkObjectResult>((await ctrl.Approve(assignedImport.Id, null, CancellationToken.None)).Result);
        Assert.IsType<OkObjectResult>((await ctrl.Unapprove(assignedImport.Id, CancellationToken.None)).Result);
        Assert.IsType<NoContentResult>(await ctrl.Delete(assignedImport.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ImportsController_Approve_LetsUnexpectedExceptionsBubbleToMiddleware()
    {
        var stubService = new ThrowingApproveImportService();
        var admin = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AdminRole],
            Permissions = [.. PermissionCatalog.All],
        };
        var ctrl = new ImportsController(stubService, null!, null!, null!, null!, null!, currentUser: admin);

        await Assert.ThrowsAsync<InvalidDataException>(() => ctrl.Approve("IMP-ERR", null, CancellationToken.None));
    }

    [Fact]
    public async Task ExportsController_EnforcesProjectScopeAcrossListExportGetByIdSingleExcelSubmitApproveUnapprove()
    {
        using var ctx = new WmsVoucherTestContext();
        ctx.Db.Projects.Add(new Project
        {
            ProjectCode = "DA-OTHER",
            ProjectName = "Dự án Khác",
            PmName = "PM Khác",
            StartDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = ProjectStatus.Active,
        });
        ctx.SeedProjectStock("MAT-001", 20m);
        ctx.Db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-OTHER",
            MaterialCode = "MAT-001",
            ActualImportQty = 20m,
        });
        await ctx.Db.SaveChangesAsync();

        var assignedExport = await ctx.Exports.CreateAsync(new CreateExportDto(
            "", "20/12/2026", "SO-1", "KH 1", WmsWarehouseIds.General,
            [WmsVoucherTestContext.ExportLine(2m)], "draft", "Keeper", "", "DA-TEST"));

        var unassignedExport = await ctx.Exports.CreateAsync(new CreateExportDto(
            "", "20/12/2026", "SO-2", "KH 2", WmsWarehouseIds.General,
            [WmsVoucherTestContext.ExportLine(2m)], "draft", "Keeper", "", "DA-OTHER"));

        var keeperId = Guid.NewGuid();
        ctx.Db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
        {
            ProjectCode = "DA-TEST",
            UserId = keeperId,
            DisplayName = "Thủ kho A",
        });
        await ctx.Db.SaveChangesAsync();

        var scopedUser = new FakeCurrentUser
        {
            Id = keeperId,
            Roles = ["Custom_Keeper"],
            Permissions =
            [
                "wms.exports.view:all",
                "wms.exports.create",
                "wms.exports.update",
                "wms.exports.approve",
                "wms.exports.unapprove",
            ],
        };
        var ctrl = new ExportsController(
            ctx.Exports,
            new WmsVoucherExcelExportService(),
            new InlineValidator<CreateExportDto>(),
            new ProjectWarehouseAccessService(ctx.Db, scopedUser),
            ctx.Db,
            scopedUser)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var listRes = Assert.IsType<OkObjectResult>((await ctrl.List(null, null, CancellationToken.None)).Result);
        var list = Assert.IsType<List<ExportDto>>(listRes.Value);
        Assert.Single(list);
        Assert.Equal(assignedExport.Id, list[0].Id);

        var excelRes = Assert.IsType<FileContentResult>(
            await ctrl.ExportExcel(null, null, ct: CancellationToken.None));
        using (var wb = new XLWorkbook(new MemoryStream(excelRes.FileContents)))
        {
            Assert.Equal(2, wb.Worksheet(1).RowsUsed().Count());
        }

        Assert.Equal(403, Assert.IsType<ObjectResult>((await ctrl.GetById(unassignedExport.Id, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await ctrl.ExportSingleExcel(unassignedExport.Id, CancellationToken.None)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await ctrl.Submit(unassignedExport.Id, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await ctrl.Approve(unassignedExport.Id, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await ctrl.Unapprove(unassignedExport.Id, CancellationToken.None)).Result).StatusCode);

        Assert.IsType<OkObjectResult>((await ctrl.GetById(assignedExport.Id, CancellationToken.None)).Result);
        Assert.IsType<FileContentResult>(await ctrl.ExportSingleExcel(assignedExport.Id, CancellationToken.None));
        Assert.IsType<OkObjectResult>((await ctrl.Submit(assignedExport.Id, CancellationToken.None)).Result);
    }

    [Fact]
    public async Task Transfers_ExportReturns_And_Stocktakes_EnforceProjectScope()
    {
        using var ctx = new WmsVoucherTestContext();
        ctx.Db.Projects.AddRange(
            new Project { ProjectCode = "DA-OTHER", ProjectName = "Dự án Khác", PmName = "PM", StartDate = DateOnly.FromDateTime(DateTime.UtcNow), Status = ProjectStatus.Active },
            new Project { ProjectCode = "DA-THIRD", ProjectName = "Dự án Ba", PmName = "PM", StartDate = DateOnly.FromDateTime(DateTime.UtcNow), Status = ProjectStatus.Active });
        ctx.SeedProjectStock("MAT-001", 20m);
        ctx.Db.ProjectInventories.Add(new ProjectInventory { ProjectCode = "DA-OTHER", MaterialCode = "MAT-001", ActualImportQty = 20m });
        await ctx.Db.SaveChangesAsync();

        var assignedTransfer = await ctx.Transfers.CreateAsync(new CreateTransferDto(
            "", "20/12/2026", WmsWarehouseIds.General, "DA-TEST",
            [WmsVoucherTestContext.TransferLine(1m)], "draft", "Keeper", "", null, "DA-TEST"));

        var unassignedTransfer = await ctx.Transfers.CreateAsync(new CreateTransferDto(
            "", "20/12/2026", "DA-OTHER", "DA-THIRD",
            [WmsVoucherTestContext.TransferLine(1m)], "draft", "Keeper", "", "DA-OTHER", "DA-THIRD"));

        var assignedExport = await ctx.Exports.CreateAsync(new CreateExportDto(
            "", "20/12/2026", "SO-ER-1", "KH", WmsWarehouseIds.General,
            [WmsVoucherTestContext.ExportLine(4m)], "approved", "Keeper", "", "DA-TEST"));
        var unassignedExport = await ctx.Exports.CreateAsync(new CreateExportDto(
            "", "20/12/2026", "SO-ER-2", "KH", WmsWarehouseIds.General,
            [WmsVoucherTestContext.ExportLine(4m)], "approved", "Keeper", "", "DA-OTHER"));

        var assignedReturn = await ctx.ExportReturns.CreateAsync(new CreateExportReturnDto(
            "", "20/12/2026", assignedExport.Id, [WmsVoucherTestContext.ExportReturnLine(1m)], "draft", "Keeper", "", "DA-TEST"));
        var unassignedReturn = await ctx.ExportReturns.CreateAsync(new CreateExportReturnDto(
            "", "20/12/2026", unassignedExport.Id, [WmsVoucherTestContext.ExportReturnLine(1m)], "draft", "Keeper", "", "DA-OTHER"));

        ctx.Db.Stocktakes.AddRange(
            new Stocktake { Id = "st-co", VoucherCode = "KK-CO", WarehouseId = WmsWarehouseIds.General, WarehouseName = "Kho tồn", Status = "pending", CreatedByName = "Admin" },
            new Stocktake { Id = "st-as", VoucherCode = "KK-AS", WarehouseId = "DA-TEST", WarehouseName = "DA-TEST", Status = "pending", CreatedByName = "Admin" },
            new Stocktake { Id = "st-un", VoucherCode = "KK-UN", WarehouseId = "DA-OTHER", WarehouseName = "DA-OTHER", Status = "pending", CreatedByName = "Admin" });

        var keeperId = Guid.NewGuid();
        ctx.Db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
        {
            ProjectCode = "DA-TEST",
            UserId = keeperId,
            DisplayName = "Thủ kho A",
        });
        await ctx.Db.SaveChangesAsync();

        var scopedUser = new FakeCurrentUser
        {
            Id = keeperId,
            Roles = ["Custom_Keeper"],
            Permissions =
            [
                "wms.transfers.view:all", "wms.transfers.create",
                "wms.export_returns.view:all", "wms.export_returns.create",
                "wms.stocktakes.view:all", "wms.stocktakes.create",
            ],
        };
        var access = new ProjectWarehouseAccessService(ctx.Db, scopedUser);

        var transfersCtrl = new TransfersController(ctx.Transfers, new WmsVoucherExcelExportService(), new CreateTransferValidator(), access, ctx.Db, scopedUser);
        var trList = Assert.IsType<List<TransferDto>>(Assert.IsType<OkObjectResult>((await transfersCtrl.List(null, null, CancellationToken.None)).Result).Value);
        Assert.Single(trList);
        Assert.Equal(assignedTransfer.Id, trList[0].Id);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await transfersCtrl.GetById(unassignedTransfer.Id, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await transfersCtrl.Submit(unassignedTransfer.Id, CancellationToken.None)).Result).StatusCode);
        Assert.IsType<OkObjectResult>((await transfersCtrl.GetById(assignedTransfer.Id, CancellationToken.None)).Result);

        var returnsCtrl = new ExportReturnsController(ctx.ExportReturns, new CreateExportReturnValidator(), new FakeFileStorage(), access, scopedUser);
        var retList = Assert.IsType<List<ExportReturnDto>>(Assert.IsType<OkObjectResult>((await returnsCtrl.List(null, null, CancellationToken.None)).Result).Value);
        Assert.Single(retList);
        Assert.Equal(assignedReturn.Id, retList[0].Id);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await returnsCtrl.GetById(unassignedReturn.Id, CancellationToken.None)).Result).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await returnsCtrl.Submit(unassignedReturn.Id, CancellationToken.None)).Result).StatusCode);
        Assert.IsType<OkObjectResult>((await returnsCtrl.GetById(assignedReturn.Id, CancellationToken.None)).Result);

        var stocktakesCtrl = new StocktakesController(ctx.Db, scopedUser, access, new StocktakeApplicationService(ctx.Db, ctx.Inventory), ctx.Inventory);
        var stList = Assert.IsType<List<StocktakeDto>>(Assert.IsType<OkObjectResult>((await stocktakesCtrl.List(CancellationToken.None)).Result).Value);
        Assert.Equal(["KK-AS", "KK-CO"], stList.Select(s => s.VoucherCode).OrderBy(c => c).ToArray());
        Assert.IsType<OkObjectResult>((await stocktakesCtrl.GetById("st-co", CancellationToken.None)).Result);
        Assert.IsType<OkObjectResult>((await stocktakesCtrl.GetById("st-as", CancellationToken.None)).Result);
        Assert.Equal(403, Assert.IsType<ObjectResult>((await stocktakesCtrl.GetById("st-un", CancellationToken.None)).Result).StatusCode);
    }

    [Fact]
    public async Task WarehouseKeepersController_PrioritizesUsersByWarehouseOperationalPermissionsWithoutRoleHardcoding()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<IdentityDbContext>(opt => opt.UseInMemoryDatabase($"keepers-{Guid.NewGuid():N}"));
        services.AddIdentity<ApplicationUser, ApplicationRole>()
            .AddEntityFrameworkStores<IdentityDbContext>();
        await using var sp = services.BuildServiceProvider();

        var userManager = sp.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = sp.GetRequiredService<RoleManager<ApplicationRole>>();

        var customOpRole = new ApplicationRole { Id = Guid.NewGuid(), Name = "Site_Inventory_Lead", IsActive = true };
        var viewerRole = new ApplicationRole { Id = Guid.NewGuid(), Name = "Report_Viewer", IsActive = true };
        await roleManager.CreateAsync(customOpRole);
        await roleManager.CreateAsync(viewerRole);
        await roleManager.AddClaimAsync(customOpRole, new Claim(PermissionCatalog.ClaimType, "wms.exports.approve"));
        await roleManager.AddClaimAsync(viewerRole, new Claim(PermissionCatalog.ClaimType, "wms.reports.view:all"));

        var opUser = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "op@namviet.vn",
            Email = "op@namviet.vn",
            Name = "Zed Operator",
            EmployeeCode = "NV-OP1",
            IsActive = true,
        };
        var viewerUser = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "view@namviet.vn",
            Email = "view@namviet.vn",
            Name = "Anh Viewer",
            EmployeeCode = "NV-VW1",
            IsActive = true,
        };
        await userManager.CreateAsync(opUser);
        await userManager.CreateAsync(viewerUser);
        await userManager.AddToRoleAsync(opUser, customOpRole.Name!);
        await userManager.AddToRoleAsync(viewerUser, viewerRole.Name!);

        var ctrl = new WarehouseKeepersController(userManager, roleManager);
        var ok = Assert.IsType<OkObjectResult>((await ctrl.List(ct: CancellationToken.None)).Result);
        var items = Assert.IsType<List<ProjectWarehouseKeeperDto>>(ok.Value);

        Assert.Equal(2, items.Count);
        Assert.Equal(opUser.Id, items[0].UserId); // prioritized first despite alphabetical 'Zed' vs 'Anh'
        Assert.Equal(viewerUser.Id, items[1].UserId);
    }

    [Fact]
    public void ObsoletePermissions_AreRemovedFromControllers()
    {
        var listComments = typeof(PurchaseOrdersController).GetMethod(nameof(PurchaseOrdersController.ListComments));
        var anyAttr = listComments?.GetCustomAttribute<RequireAnyPermissionAttribute>();
        Assert.NotNull(anyAttr);
        Assert.Equal(PermissionPolicies.AnyName("purchasing.orders.view", "wms.imports.view:all"), anyAttr!.Policy);

        var clearProjects = typeof(ProjectsController).GetMethod(nameof(ProjectsController.ClearAll));
        var reqAttr = clearProjects?.GetCustomAttribute<RequirePermissionAttribute>();
        Assert.NotNull(reqAttr);
        Assert.Equal("wms.projects.update", reqAttr!.Permission);
    }

    private sealed class ThrowingApproveImportService : IImportApplicationService
    {
        public Task<ImportDto?> GetByIdAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<ImportDto?>(new ImportDto(
                id, "NK-ERR", "20/12/2026", "NCC", "PO-1", 0m, "pending", "pending", "", null, "",
                [], "Admin", "", WmsWarehouseIds.General, false, null, "2026-12-20T00:00:00Z"));

        public Task<ImportDto?> ApproveAsync(string id, ApproveImportRequest? request = null, CancellationToken ct = default) =>
            throw new InvalidDataException("Simulated unexpected DB/storage error");
        public Task<ImportDto?> ApproveAsync(string id, ApproveImportRequest? request, bool allowExportEvidenceBypass, CancellationToken ct = default) =>
            throw new InvalidDataException("Simulated unexpected DB/storage error");

        public Task<List<ImportDto>> ListAsync(DateOnly? dateFrom = null, DateOnly? dateTo = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<List<ImportDto>> ListApprovedForExportAsync(DateOnly? dateFrom = null, DateOnly? dateTo = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ImportDto> CreateAsync(CreateImportDto dto, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ImportDto?> UpdateAsync(string id, CreateImportDto dto, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ImportDto?> UnapproveAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ImportDto?> SubmitAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteAsync(string id, bool allowPendingForAdmin, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteAsync(string id, bool allowDraft, bool allowPending, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<PoImportPreviewDto> PreviewImportFromPurchaseOrderAsync(string poCode, string? excludeTicketCode = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ImportDto> CreateDraftFromPurchaseOrderAsync(string poCode, CreateImportFromPoRequest? request = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ImportDto?> UpdateReceiptEvaluationAsync(string id, string? evaluation, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ImportDto?> UpdateInvoiceAsync(string id, UpdateImportInvoiceRequest request, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ImportAttachmentDto?> UploadAttachmentAsync(string id, string kind, string fileName, string contentType, Stream content, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<ImportAttachmentDto?> GetAttachmentAsync(string id, Guid attachmentId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteAttachmentAsync(string id, Guid attachmentId, CancellationToken ct = default) => throw new NotImplementedException();
    }
}
