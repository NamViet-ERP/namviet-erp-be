using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public sealed class FactoryPlanScopeSeparationTests : IDisposable
{
    private readonly WarehouseDbContext _db;

    public FactoryPlanScopeSeparationTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"factory-scope-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        SeedBaseline();
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    private void SeedBaseline()
    {
        _db.WmsWarehouses.Add(new WmsWarehouse
        {
            Id = WmsWarehouseIds.Factory,
            Code = WmsWarehouseIds.Factory,
            Name = "Kho vật tư phụ",
            Group = "Kho công ty",
            Status = "active",
        });
        _db.WmsSettings.Add(new WmsSetting
        {
            Key = WmsSettingsKeys.FactoryWarehouseId,
            Value = WmsWarehouseIds.Factory,
        });
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-SCOPE-1",
            ProjectName = "Dự án Scope Test",
            PmName = "PM Test",
            StartDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = ProjectStatus.Active,
        });
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-FAC-01",
            MaterialName = "Vật tư nhà máy 01",
            Unit = "Cái",
            IsActive = true,
        });
        _db.SaveChanges();
    }

    private PurchasePlanService BuildService(FakeCurrentUser user) =>
        new(
            _db,
            new PurchasePlanCodeGenerator(_db),
            user,
            new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator(),
            new InventoryDomainService(_db));

    private static FakeCurrentUser FactoryOnlyUser() => new()
    {
        Roles = [RolePermissionTemplates.ProductionRole],
        Permissions =
        [
            "purchasing.factory.view",
            "purchasing.factory.create",
            "purchasing.factory.update",
        ],
    };

    private static FakeCurrentUser FullPlanUser() => new()
    {
        Roles = [RolePermissionTemplates.ProcurementRole],
        Permissions =
        [
            "purchasing.plans.view",
            "purchasing.plans.create",
            "purchasing.plans.update",
            "purchasing.plans.import",
            "purchasing.plans.submit",
            "purchasing.plans.remake",
        ],
    };

    [Fact]
    public async Task FactoryPurchasingController_Summary_AllowsFactoryViewOrPlansView()
    {
        var method = typeof(FactoryPurchasingController).GetMethod(nameof(FactoryPurchasingController.Summary));
        var anyAttr = method?.GetCustomAttribute<RequireAnyPermissionAttribute>();
        Assert.NotNull(anyAttr);
        Assert.Equal(PermissionPolicies.AnyName("purchasing.factory.view", "purchasing.plans.view"), anyAttr!.Policy);

        var idOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase($"factory-scope-id-{Guid.NewGuid():N}")
            .Options;
        using var idDb = new IdentityDbContext(idOptions);
        var dashboard = new PurchasingDashboardService(_db, idDb, new InventoryDomainService(_db));
        var ctrl = new FactoryPurchasingController(dashboard);
        var ok = Assert.IsType<OkObjectResult>((await ctrl.Summary(CancellationToken.None)).Result);
        Assert.IsType<FactoryPurchasingSummaryDto>(ok.Value);
    }

    [Fact]
    public async Task FactoryOnlyUser_CanCrudSubmitReviseFactoryPlan_AndIsBlockedFromProjectPlans()
    {
        var planUser = FullPlanUser();
        var planSvc = BuildService(planUser);

        var projectPlan = await planSvc.CreateAsync(new CreatePurchasePlanRequest(
            "DA-SCOPE-1",
            "KHMH dự án",
            PurchasePlanKinds.Plan,
            [new CreatePurchasePlanLineRequest("VT-FAC-01", "Vật tư nhà máy 01", "Cái", 5m)],
            PurchaseTargetScopes.Project));

        var rejectedProjectPlan = await planSvc.CreateAsync(new CreatePurchasePlanRequest(
            "DA-SCOPE-1",
            "KHMH dự án bị từ chối",
            PurchasePlanKinds.Plan,
            [new CreatePurchasePlanLineRequest("VT-FAC-01", "Vật tư nhà máy 01", "Cái", 2m)],
            PurchaseTargetScopes.Project));
        await planSvc.SubmitAsync(rejectedProjectPlan.Code);
        await planSvc.RejectAsync(rejectedProjectPlan.Code, new RejectPurchasePlanRequest("Sai số lượng"));

        var approvedProjectPlan = await planSvc.CreateAsync(new CreatePurchasePlanRequest(
            "DA-SCOPE-1",
            "KHMH dự án đã duyệt",
            PurchasePlanKinds.Plan,
            [new CreatePurchasePlanLineRequest("VT-FAC-01", "Vật tư nhà máy 01", "Cái", 3m)],
            PurchaseTargetScopes.Project));
        await planSvc.SubmitAsync(approvedProjectPlan.Code);
        await planSvc.ApproveL1Async(approvedProjectPlan.Code);
        await planSvc.ApproveL2Async(approvedProjectPlan.Code);
        var revOnProject = await planSvc.CreateRevisionAsync(approvedProjectPlan.Code, new CreatePurchasePlanRevisionRequest("Sửa dự án"));
        Assert.NotNull(revOnProject);

        var factoryOnlySvc = BuildService(FactoryOnlyUser());

        // 1. Factory-only user CAN create, update, submit, delete factory plans
        var factoryPlan = await factoryOnlySvc.CreateAsync(new CreatePurchasePlanRequest(
            null,
            "Đề nghị nhà máy",
            PurchasePlanKinds.Plan,
            [new CreatePurchasePlanLineRequest("VT-FAC-01", "Vật tư nhà máy 01", "Cái", 10m)],
            PurchaseTargetScopes.Factory));
        Assert.Equal(PurchaseTargetScopes.Factory, factoryPlan.TargetScope);

        var updatedFactory = await factoryOnlySvc.UpdateAsync(factoryPlan.Code, new UpdatePurchasePlanRequest("Cập nhật NM", null, null));
        Assert.Equal("Cập nhật NM", updatedFactory!.Note);

        var submittedFactory = await factoryOnlySvc.SubmitAsync(factoryPlan.Code);
        Assert.Equal(PurchasePlanStatuses.PendingL1, submittedFactory!.Status);

        // List & Variance show ONLY factory plans
        var list = await factoryOnlySvc.ListAsync(1, 20, null, null, null, null, null, null);
        Assert.Single(list.Items);
        Assert.Equal(factoryPlan.Code, list.Items[0].Code);

        var variance = await factoryOnlySvc.GetVarianceAsync();
        Assert.Single(variance);
        Assert.Equal(factoryPlan.Code, variance[0].PlanCode);

        // 2. Factory-only user is FORBIDDEN on ALL project plan operations
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.CreateAsync(new CreatePurchasePlanRequest(
            "DA-SCOPE-1", "Blocked", PurchasePlanKinds.Plan, null, PurchaseTargetScopes.Project)));

        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.ConfirmImportAsync(new ConfirmPurchasePlanImportRequest(
            "DA-SCOPE-1",
            "Blocked import",
            [new PurchasePlanImportLinePreviewDto(
                1, 1, null, null, "VT-FAC-01", "Vật tư nhà máy 01", null, "Cái", 1m, null,
                null, null, null, null, null, null, null, null, null, null, null,
                null, null, null, null, null, null, null, null, null, null, null, null, null, null,
                [], true)],
            PurchaseTargetScopes.Project)));

        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.GetByCodeAsync(projectPlan.Code));
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.UpdateAsync(projectPlan.Code, new UpdatePurchasePlanRequest("X", null, null)));
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.DeleteAsync(projectPlan.Code));
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.SubmitAsync(projectPlan.Code));
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.RemakeAsync(rejectedProjectPlan.Code));
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.ReviseAsync(approvedProjectPlan.Code));
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.ListRevisionsAsync(approvedProjectPlan.Code));
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.CreateRevisionAsync(approvedProjectPlan.Code, new CreatePurchasePlanRevisionRequest("Blocked")));
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.UpdateRevisionAsync(
            approvedProjectPlan.Code,
            revOnProject!.Id,
            new UpdatePurchasePlanRevisionRequest("Blocked", null, [new UpdatePurchasePlanRevisionLineRequest(
                PlanLineId: approvedProjectPlan.Lines[0].Id,
                MaterialCode: "VT-FAC-01",
                ProductName: "Vật tư nhà máy 01",
                Unit: "Cái",
                Quantity: 4m)])));
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.SubmitRevisionAsync(approvedProjectPlan.Code, revOnProject!.Id));
        await Assert.ThrowsAsync<ForbiddenException>(() => factoryOnlySvc.DeleteRevisionAsync(approvedProjectPlan.Code, revOnProject!.Id));
    }
}
