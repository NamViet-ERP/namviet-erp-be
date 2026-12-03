using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class AdminUnapprovePurchasingTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly IdentityDbContext _identityDb;
    private readonly MutableUser _user = new();
    private readonly InventoryDomainService _inventory;
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;
    private readonly PurchaseEstimateService _estimates;
    private readonly SupplierDirectoryService _suppliers;

    public AdminUnapprovePurchasingTests()
    {
        var whOptions = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"admin-unapprove-pur-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(whOptions);

        var idOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase($"admin-unapprove-id-{Guid.NewGuid():N}")
            .Options;
        _identityDb = new IdentityDbContext(idOptions);

        _inventory = new InventoryDomainService(_db);
        var activity = new FakeActivityEventWriter();
        var planGen = new PurchasePlanCodeGenerator(_db);

        _plans = new PurchasePlanService(
            _db, planGen, _user, activity,
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator(),
            _inventory);

        _orders = new PurchaseOrderService(
            _db, new PurchaseOrderCodeGenerator(_db), _plans, _user, activity,
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(),
            new UpdatePurchaseOrderRequestValidator(),
            _inventory);

        _estimates = new PurchaseEstimateService(_db, _identityDb, _user, planGen, _plans);
        _suppliers = new SupplierDirectoryService(_db, _user);

        Seed();
    }

    public void Dispose()
    {
        _db.Dispose();
        _identityDb.Dispose();
    }

    private void Seed()
    {
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-01",
            ProjectName = "Dự án thử nghiệm",
            PmName = "PM",
            StartDate = new DateOnly(2026, 1, 1),
            Status = ProjectStatus.Active,
        });
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-001",
            MaterialName = "Ống thép D50",
            CategoryId = 1,
            Unit = "Cây",
            IsActive = true,
        });
        _db.Suppliers.Add(new Supplier
        {
            Id = 1,
            SupplierCode = "NCC-0001",
            SupplierName = "Công ty Thép Việt",
            MaxDebtDays = 30,
            ApprovalStatus = SupplierApprovalStatuses.Approved,
        });
        _db.SaveChanges();
    }

    private async Task<PurchasePlanDetailDto> SeedApprovedPlanAsync(decimal qty = 10m)
    {
        var created = await _plans.CreateAsync(new CreatePurchasePlanRequest("DA-01", "Kế hoạch test"));
        var plan = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == created.Code);
        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 1,
            MaterialCode = "VT-001",
            ProductName = "Ống thép D50",
            Unit = "Cây",
            Quantity = qty,
            ProposalSupplierName = "Công ty Thép Việt",
            SelectedSupplierName = "Công ty Thép Việt",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 100000m,
            BudgetAmount = 100000m * qty,
            SelectedUnitPrice = 95000m,
            SelectedAmount = 95000m * qty,
        });
        _plans.RecalcTotals(plan);
        await _db.SaveChangesAsync();
        await _plans.SubmitAsync(plan.Code);
        await _plans.ApproveL1Async(plan.Code);
        return (await _plans.ApproveL2Async(plan.Code))!;
    }

    private async Task<PurchaseOrderDetailDto> SeedPlacedOrderAsync(string planCode, int planLineId, decimal qty)
    {
        var po = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            planCode,
            SupplierId: 1,
            OrderDate: null,
            Note: null,
            Lines: [new CreatePurchaseOrderLineRequest(planLineId, qty, 95000m, null, null)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])]));
        await _orders.ApproveAsync(po.Code);
        return (await _orders.PlaceAsync(po.Code))!;
    }

    // ---------- 1. PurchaseOrder ----------

    [Fact]
    public async Task PurchaseOrder_Unapprove_PlacedPo_AsAdmin_Succeeds_AndRevertsOrderedQty()
    {
        _user.SetAdmin();
        var plan = await SeedApprovedPlanAsync(10m);
        var po = await SeedPlacedOrderAsync(plan.Code, plan.Lines[0].Id, 4m);

        var lineBefore = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id);
        Assert.Equal(4m, lineBefore.OrderedQty);

        var result = await _orders.UnapproveAsync(po.Code);

        Assert.NotNull(result);
        Assert.Equal(PurchaseOrderApprovalStatuses.Draft, result!.ApprovalStatus);
        Assert.Equal(PurchaseOrderPlacementStatuses.NotPlaced, result.OrderPlacementStatus);
        Assert.Null(result.ApprovedByName);
        Assert.Null(result.ApprovedAt);

        var storedOrder = await _db.PurchaseOrders.AsNoTracking().FirstAsync(o => o.Code == po.Code);
        Assert.Null(storedOrder.PlacedById);
        Assert.Null(storedOrder.PlacedByName);
        Assert.Null(storedOrder.PlacedAt);

        var lineAfter = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id);
        Assert.Equal(0m, lineAfter.OrderedQty);
        Assert.Equal(PurchaseLineStatuses.NotPurchased, lineAfter.PurchaseStatus);
    }

    [Fact]
    public async Task PurchaseOrder_Unapprove_PlacedPo_AsNonAdmin_Blocked()
    {
        _user.SetAdmin();
        var plan = await SeedApprovedPlanAsync(10m);
        var po = await SeedPlacedOrderAsync(plan.Code, plan.Lines[0].Id, 4m);

        _user.SetNonAdmin(["purchasing.orders.unapprove"]);
        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.UnapproveAsync(po.Code));
        Assert.Contains("đã đặt hàng", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PurchaseOrder_Unapprove_PlacedPo_AsAdmin_Blocked_WhenActiveWarehouseTxExists()
    {
        _user.SetAdmin();
        var plan = await SeedApprovedPlanAsync(10m);
        var po = await SeedPlacedOrderAsync(plan.Code, plan.Lines[0].Id, 4m);

        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-LINKED-1",
            TransactionType = TransactionType.Import,
            ReferenceCode = po.Code,
            ApprovalStatus = ApprovalStatus.Draft,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
        });
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.UnapproveAsync(po.Code));
    }

    [Fact]
    public async Task PurchaseOrder_Unapprove_PlacedPo_AsAdmin_Blocked_WhenNonCancelledPaymentExists()
    {
        _user.SetAdmin();
        var plan = await SeedApprovedPlanAsync(10m);
        var po = await SeedPlacedOrderAsync(plan.Code, plan.Lines[0].Id, 4m);

        _db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "TT-0001",
            PoCode = po.Code,
            StageNumber = 1,
            Amount = 1000m,
            DueDate = new DateOnly(2026, 2, 1),
            Status = PurchasePaymentStatuses.Draft,
        });
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.UnapproveAsync(po.Code));
    }

    [Fact]
    public async Task PurchaseOrder_Unapprove_PlacedPo_AsAdmin_Blocked_WhenNonRejectedDefectExists()
    {
        _user.SetAdmin();
        var plan = await SeedApprovedPlanAsync(10m);
        var po = await SeedPlacedOrderAsync(plan.Code, plan.Lines[0].Id, 4m);

        _db.PurchaseDefects.Add(new PurchaseDefect
        {
            TicketCode = "HL-0001",
            SourceType = PurchaseDefectSourceTypes.Po,
            PoCode = po.Code,
            PlanCode = plan.Code,
            ProjectCode = "DA-01",
            Status = PurchaseDefectStatuses.Draft,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
        });
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.UnapproveAsync(po.Code));
    }

    [Fact]
    public async Task PurchaseOrder_Unapprove_PlacedPo_AsAdmin_Allowed_WhenLinkedDocsRejectedOrCancelled()
    {
        _user.SetAdmin();
        var plan = await SeedApprovedPlanAsync(10m);
        var po = await SeedPlacedOrderAsync(plan.Code, plan.Lines[0].Id, 4m);

        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-REJ-1",
            TransactionType = TransactionType.Import,
            ReferenceCode = po.Code,
            ApprovalStatus = ApprovalStatus.Rejected,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
        });
        _db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "TT-CAN-1",
            PoCode = po.Code,
            StageNumber = 1,
            Amount = 1000m,
            DueDate = new DateOnly(2026, 2, 1),
            Status = PurchasePaymentStatuses.Cancelled,
        });
        _db.PurchaseDefects.Add(new PurchaseDefect
        {
            TicketCode = "HL-REJ-1",
            SourceType = PurchaseDefectSourceTypes.Po,
            PoCode = po.Code,
            PlanCode = plan.Code,
            ProjectCode = "DA-01",
            Status = PurchaseDefectStatuses.Rejected,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
        });
        await _db.SaveChangesAsync();

        var result = await _orders.UnapproveAsync(po.Code);
        Assert.NotNull(result);
        Assert.Equal(PurchaseOrderApprovalStatuses.Draft, result!.ApprovalStatus);
        Assert.Equal(PurchaseOrderPlacementStatuses.NotPlaced, result.OrderPlacementStatus);
    }

    // ---------- 2. PurchasePlan ----------

    [Fact]
    public async Task PurchasePlan_Unapprove_ApprovedPlan_ResetsToDraftAndClearsApprovals()
    {
        _user.SetAdmin();
        var plan = await SeedApprovedPlanAsync(10m);

        var result = await _plans.UnapproveAsync(plan.Code);

        Assert.NotNull(result);
        Assert.Equal(PurchasePlanStatuses.Draft, result!.Status);
        Assert.Null(result.SubmittedAt);
        Assert.Null(result.L1ApprovedByName);
        Assert.Null(result.L1ApprovedAt);
        Assert.Null(result.L2ApprovedByName);
        Assert.Null(result.L2ApprovedAt);
    }

    [Fact]
    public async Task PurchasePlan_Unapprove_Blocked_WhenNonCancelledPoExists()
    {
        _user.SetAdmin();
        var plan = await SeedApprovedPlanAsync(10m);
        await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new CreatePurchaseOrderLineRequest(plan.Lines[0].Id, 2m, 95000m, null, null)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["INVOICE"])]));

        await Assert.ThrowsAsync<PurchasingConflictException>(() => _plans.UnapproveAsync(plan.Code));
    }

    [Fact]
    public async Task PurchasePlan_Unapprove_Blocked_WhenFactoryIssuedQtyPositive()
    {
        _user.SetAdmin();
        var plan = await SeedApprovedPlanAsync(10m);
        var line = await _db.PurchasePlanLines.FirstAsync(l => l.Id == plan.Lines[0].Id);
        line.FactoryIssuedQty = 2m;
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<PurchasingConflictException>(() => _plans.UnapproveAsync(plan.Code));
    }

    [Fact]
    public async Task PurchasePlan_Unapprove_Blocked_WhenSuperseded()
    {
        _user.SetAdmin();
        var plan = await SeedApprovedPlanAsync(10m);
        var entity = await _db.PurchasePlans.FirstAsync(p => p.Code == plan.Code);
        entity.SupersededByPlanCode = "KHMH-REV-2";
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<PurchasingConflictException>(() => _plans.UnapproveAsync(plan.Code));
    }

    [Fact]
    public async Task PurchasePlan_Unapprove_Controller_ReturnsForbid_ForNonAdmin()
    {
        _user.SetNonAdmin();
        var ctrl = new PurchasePlansController(_plans, null!, null!, _db, _user)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await ctrl.Unapprove("KHMH-ANY", CancellationToken.None);
        Assert.IsType<ForbidResult>(result.Result);
    }

    // ---------- 3. PurchaseEstimate ----------

    [Fact]
    public async Task PurchaseEstimate_Unapprove_Approved_ResetsToDraftAndApprovals()
    {
        _user.SetAdmin();
        var est = await _estimates.CreateAsync(new CreatePurchaseEstimateRequest(
            "DA-01", "Dự toán vật tư", [new PurchaseEstimateLineInput("VT-001", 5m, 100000m)]));
        await _estimates.SubmitForApprovalAsync(est.Id);
        await _estimates.ApproveLevelAsync(est.Id, 1, "OK duyệt");

        var unapproved = await _estimates.UnapproveAsync(est.Id);

        Assert.NotNull(unapproved);
        Assert.Equal(PurchaseEstimateStatuses.Draft, unapproved!.Status);
        Assert.Null(unapproved.ReviewedByName);
        Assert.All(unapproved.Approvals, a =>
        {
            Assert.Equal("pending", a.Status);
            Assert.Null(a.ActionByName);
            Assert.Null(a.ActionAt);
            Assert.Null(a.Note);
        });
    }

    [Fact]
    public async Task PurchaseEstimate_Unapprove_Blocked_WhenConvertedPlanExists()
    {
        _user.SetAdmin();
        var est = await _estimates.CreateAsync(new CreatePurchaseEstimateRequest(
            "DA-01", "Dự toán vật tư", [new PurchaseEstimateLineInput("VT-001", 5m, 100000m)]));
        await _estimates.SubmitForApprovalAsync(est.Id);
        await _estimates.ApproveLevelAsync(est.Id, 1, "OK");
        await _estimates.ConvertToPlanAsync(est.Id);

        await Assert.ThrowsAsync<PurchasingConflictException>(() => _estimates.UnapproveAsync(est.Id));
    }

    [Fact]
    public async Task PurchaseEstimate_Unapprove_Controller_ReturnsForbid_ForNonAdmin()
    {
        _user.SetNonAdmin();
        var ctrl = new PurchaseEstimatesController(_estimates, _user)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = await ctrl.Unapprove(Guid.NewGuid(), CancellationToken.None);
        Assert.IsType<ForbidResult>(result.Result);
    }

    // ---------- 4. Supplier ----------

    [Fact]
    public async Task Supplier_Unapprove_Approved_AsAdmin_ResetsToNew()
    {
        _user.SetAdmin();
        var ctrl = new SuppliersController(_db, null!, _user, directoryService: _suppliers)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var res = await ctrl.Unapprove(1, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(res.Result);
        var dto = Assert.IsType<Modules.Warehouse.Application.DTOs.SupplierDto>(ok.Value);
        Assert.Equal(SupplierApprovalStatuses.New, dto.ApprovalStatus);
    }

    [Fact]
    public async Task Supplier_Unapprove_Controller_ReturnsForbid_ForNonAdmin()
    {
        _user.SetNonAdmin();
        var ctrl = new SuppliersController(_db, null!, _user, directoryService: _suppliers)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var res = await ctrl.Unapprove(1, CancellationToken.None);
        Assert.IsType<ForbidResult>(res.Result);
    }

    private sealed class MutableUser : ICurrentUser
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Email => "test@namviet.vn";
        public string Name { get; set; } = "Admin User";
        public string EmployeeCode => "NV-01";
        public int? EmployeeId => null;
        public IReadOnlyList<string> Roles { get; private set; } = [RolePermissionTemplates.AdminRole];
        public IReadOnlyList<string> Permissions { get; private set; } = [.. PermissionCatalog.All];
        public bool IsAuthenticated => true;

        public void SetAdmin()
        {
            Roles = [RolePermissionTemplates.AdminRole];
            Permissions = [.. PermissionCatalog.All];
        }

        public void SetNonAdmin(IReadOnlyList<string>? permissions = null)
        {
            Roles = ["PurchasingStaff"];
            Permissions = permissions ?? [];
        }

        public bool IsInRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
        public bool HasPermission(string permission) =>
            IsInRole(RolePermissionTemplates.AdminRole) || Permissions.Contains(permission);
    }
}
