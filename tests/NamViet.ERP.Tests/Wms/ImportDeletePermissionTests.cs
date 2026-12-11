using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Wms;

public sealed class ImportDeletePermissionTests
{
    [Fact]
    public async Task Delete_without_create_or_cancel_pending_returns_Forbid()
    {
        using var ctx = new WmsVoucherTestContext();
        var created = await ctx.Imports.CreateAsync(DraftImport());
        var user = new FakeCurrentUser
        {
            Roles = ["Warehouse_Keeper"],
            Permissions = ["wms.imports.view:all"],
        };
        var controller = CreateController(ctx, user);

        var result = await controller.Delete(created.Id, default);

        Assert.IsType<ForbidResult>(result);
        Assert.NotNull(await ctx.Imports.GetByIdAsync(created.Id));
    }

    [Fact]
    public async Task Delete_draft_with_only_create_permission_returns_NoContent()
    {
        using var ctx = new WmsVoucherTestContext();
        var created = await ctx.Imports.CreateAsync(DraftImport());
        var user = new FakeCurrentUser
        {
            Roles = ["Procurement"],
            Permissions = ["wms.imports.create"],
        };
        var controller = CreateController(ctx, user);

        var result = await controller.Delete(created.Id, default);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await ctx.Imports.GetByIdAsync(created.Id));
    }

    [Fact]
    public async Task Delete_pending_with_only_create_permission_returns_BadRequest_and_keeps_import()
    {
        using var ctx = new WmsVoucherTestContext();
        var created = await ctx.Imports.CreateAsync(PendingImport());
        var user = new FakeCurrentUser
        {
            Roles = ["Procurement"],
            Permissions = ["wms.imports.create"],
        };
        var controller = CreateController(ctx, user);

        var result = await controller.Delete(created.Id, default);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("chờ duyệt", Assert.IsType<string>(badRequest.Value));
        Assert.NotNull(await ctx.Imports.GetByIdAsync(created.Id));
    }

    [Fact]
    public async Task Delete_pending_with_only_cancel_pending_permission_returns_NoContent_and_removes_import()
    {
        using var ctx = new WmsVoucherTestContext();
        var created = await ctx.Imports.CreateAsync(PendingImport());
        var user = new FakeCurrentUser
        {
            Roles = ["Procurement"],
            Permissions = ["wms.imports.cancel_pending"],
        };
        var controller = CreateController(ctx, user);

        var result = await controller.Delete(created.Id, default);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await ctx.Imports.GetByIdAsync(created.Id));
    }

    [Fact]
    public async Task Delete_draft_with_only_cancel_pending_permission_returns_BadRequest_and_keeps_import()
    {
        using var ctx = new WmsVoucherTestContext();
        var created = await ctx.Imports.CreateAsync(DraftImport());
        var user = new FakeCurrentUser
        {
            Roles = ["Procurement"],
            Permissions = ["wms.imports.cancel_pending"],
        };
        var controller = CreateController(ctx, user);

        var result = await controller.Delete(created.Id, default);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(badRequest.Value)));
        Assert.NotNull(await ctx.Imports.GetByIdAsync(created.Id));
    }

    [Fact]
    public async Task Delete_draft_and_pending_as_admin_returns_NoContent()
    {
        using var ctx = new WmsVoucherTestContext();
        var draft = await ctx.Imports.CreateAsync(DraftImport());
        var pending = await ctx.Imports.CreateAsync(PendingImport());
        var admin = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AdminRole],
            Permissions = [],
        };
        var controller = CreateController(ctx, admin);

        Assert.IsType<NoContentResult>(await controller.Delete(draft.Id, default));
        Assert.IsType<NoContentResult>(await controller.Delete(pending.Id, default));
        Assert.Null(await ctx.Imports.GetByIdAsync(draft.Id));
        Assert.Null(await ctx.Imports.GetByIdAsync(pending.Id));
    }

    private static ImportsController CreateController(WmsVoucherTestContext ctx, FakeCurrentUser user) =>
        new(ctx.Imports, null!, null!, null!, null!, null!, ctx.Db, user);

    private static CreateImportDto DraftImport() =>
        new("", "27/10/2026", "NCC Test", "REF-DRAFT", 5000m, "draft", "pending", "", "Keeper",
            [WmsVoucherTestContext.ImportLine(5)], "Test", "", WmsWarehouseIds.General, false, "DA-TEST");

    private static CreateImportDto PendingImport() =>
        new("", "27/10/2026", "NCC Test", "REF-PENDING", 5000m, "pending", "pending", "", "Keeper",
            [WmsVoucherTestContext.ImportLine(5)], "Test", "", WmsWarehouseIds.General, false, "DA-TEST");
}
