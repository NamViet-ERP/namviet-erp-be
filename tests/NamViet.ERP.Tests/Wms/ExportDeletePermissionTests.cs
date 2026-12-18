using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Wms;

public sealed class ExportDeletePermissionTests
{
    [Fact]
    public void PermissionCatalog_includes_export_cancel_pending()
    {
        Assert.True(PermissionCatalog.IsValid("wms.exports.cancel_pending"));
    }

    [Fact]
    public async Task Delete_with_only_update_permission_returns_Forbid()
    {
        using var ctx = new WmsVoucherTestContext();
        ctx.SeedProjectStock("MAT-001", 100m);
        var created = await ctx.Exports.CreateAsync(DraftExport());
        var user = AssignedUser("wms.exports.update");
        SeedKeeperAssignment(ctx, user.Id);
        var controller = CreateController(ctx, user);

        var result = await controller.Delete(created.Id, default);

        Assert.IsType<ForbidResult>(result);
        Assert.NotNull(await ctx.Exports.GetByIdAsync(created.Id));
    }

    [Fact]
    public async Task Delete_draft_with_only_create_permission_returns_NoContent()
    {
        using var ctx = new WmsVoucherTestContext();
        ctx.SeedProjectStock("MAT-001", 100m);
        var created = await ctx.Exports.CreateAsync(DraftExport());
        var user = AssignedUser("wms.exports.create");
        SeedKeeperAssignment(ctx, user.Id);
        var controller = CreateController(ctx, user);

        var result = await controller.Delete(created.Id, default);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await ctx.Exports.GetByIdAsync(created.Id));
    }

    [Fact]
    public async Task Delete_pending_with_only_create_permission_returns_BadRequest_and_keeps_export()
    {
        using var ctx = new WmsVoucherTestContext();
        ctx.SeedProjectStock("MAT-001", 100m);
        var created = await ctx.Exports.CreateAsync(PendingExport());
        var user = AssignedUser("wms.exports.create");
        SeedKeeperAssignment(ctx, user.Id);
        var controller = CreateController(ctx, user);

        var result = await controller.Delete(created.Id, default);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("hủy phiếu xuất kho dự kiến", Assert.IsType<string>(badRequest.Value));
        Assert.NotNull(await ctx.Exports.GetByIdAsync(created.Id));
    }

    [Fact]
    public async Task Delete_pending_with_only_cancel_pending_permission_returns_NoContent_and_removes_export()
    {
        using var ctx = new WmsVoucherTestContext();
        ctx.SeedProjectStock("MAT-001", 100m);
        var created = await ctx.Exports.CreateAsync(PendingExport());
        var user = AssignedUser("wms.exports.cancel_pending");
        SeedKeeperAssignment(ctx, user.Id);
        var controller = CreateController(ctx, user);

        var result = await controller.Delete(created.Id, default);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await ctx.Exports.GetByIdAsync(created.Id));
    }

    [Fact]
    public async Task Delete_draft_with_only_cancel_pending_permission_returns_BadRequest_and_keeps_export()
    {
        using var ctx = new WmsVoucherTestContext();
        ctx.SeedProjectStock("MAT-001", 100m);
        var created = await ctx.Exports.CreateAsync(DraftExport());
        var user = AssignedUser("wms.exports.cancel_pending");
        SeedKeeperAssignment(ctx, user.Id);
        var controller = CreateController(ctx, user);

        var result = await controller.Delete(created.Id, default);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(badRequest.Value)));
        Assert.NotNull(await ctx.Exports.GetByIdAsync(created.Id));
    }

    [Fact]
    public async Task Delete_draft_and_pending_as_admin_returns_NoContent()
    {
        using var ctx = new WmsVoucherTestContext();
        ctx.SeedProjectStock("MAT-001", 100m);
        var draft = await ctx.Exports.CreateAsync(DraftExport());
        var pending = await ctx.Exports.CreateAsync(PendingExport());
        var admin = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AdminRole],
            Permissions = [],
        };
        var controller = CreateController(ctx, admin);

        Assert.IsType<NoContentResult>(await controller.Delete(draft.Id, default));
        Assert.IsType<NoContentResult>(await controller.Delete(pending.Id, default));
        Assert.Null(await ctx.Exports.GetByIdAsync(draft.Id));
        Assert.Null(await ctx.Exports.GetByIdAsync(pending.Id));
    }

    private static FakeCurrentUser AssignedUser(params string[] permissions) =>
        new()
        {
            Id = Guid.Parse("22222222-3333-4444-5555-666666666666"),
            Roles = [RolePermissionTemplates.WarehouseRole],
            Permissions = permissions,
        };

    private static void SeedKeeperAssignment(WmsVoucherTestContext ctx, Guid userId)
    {
        ctx.Db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
        {
            ProjectCode = "DA-TEST",
            UserId = userId,
            DisplayName = "Thủ kho Test",
        });
        ctx.Db.SaveChanges();
    }

    private static ExportsController CreateController(WmsVoucherTestContext ctx, FakeCurrentUser user) =>
        new(
            ctx.Exports,
            null!,
            new InlineValidator<CreateExportDto>(),
            new ProjectWarehouseAccessService(ctx.Db, user),
            ctx.Db,
            user);

    private static CreateExportDto DraftExport() =>
        new("", "18/12/2026", "SO-DRAFT", "Công ty Test", WmsWarehouseIds.General,
            [WmsVoucherTestContext.ExportLine(1m)], "draft", "Keeper", "", "DA-TEST");

    private static CreateExportDto PendingExport() =>
        new("", "18/12/2026", "SO-PENDING", "Công ty Test", WmsWarehouseIds.General,
            [WmsVoucherTestContext.ExportLine(1m)], "pending", "Keeper", "", "DA-TEST");
}
