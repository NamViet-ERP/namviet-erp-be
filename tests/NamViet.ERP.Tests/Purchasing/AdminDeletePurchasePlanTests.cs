using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Purchasing;

public class AdminDeletePurchasePlanTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly MutableUser _user = new();
    private readonly RecordingActivityWriter _activity = new();
    private readonly PurchasePlanService _planService;

    public AdminDeletePurchasePlanTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"admin-del-plan-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);

        _planService = new PurchasePlanService(
            _db,
            new PurchasePlanCodeGenerator(_db),
            _user,
            _activity,
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator(),
            new InventoryDomainService(_db));

        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-DEL-01",
            ProjectName = "Dự án Kiểm Định Xóa KHMH",
            PmName = "Nguyễn Văn An",
            StartDate = new DateOnly(2026, 1, 1),
            Status = ProjectStatus.Active,
        });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private async Task<PurchasePlan> SeedPlanAsync(
        string code,
        string status = PurchasePlanStatuses.Draft,
        string kind = PurchasePlanKinds.Plan,
        string targetScope = PurchaseTargetScopes.Project,
        decimal orderedQty = 0m,
        decimal receivedQty = 0m,
        decimal defectQty = 0m,
        decimal factoryIssuedQty = 0m,
        string? supersedesPlanCode = null,
        string? supersededByPlanCode = null,
        string? remadeFromCode = null,
        string? remadeToCode = null,
        string? rootPlanCode = null,
        int revisionNumber = 1,
        bool isLatestRevision = true)
    {
        var plan = new PurchasePlan
        {
            Code = code,
            ProjectCode = targetScope == PurchaseTargetScopes.Factory ? null : "DA-DEL-01",
            TargetScope = targetScope,
            TargetWarehouseId = targetScope == PurchaseTargetScopes.Factory ? "wh-factory" : null,
            Kind = kind,
            Status = status,
            RootPlanCode = rootPlanCode,
            RevisionNumber = revisionNumber,
            SupersedesPlanCode = supersedesPlanCode,
            SupersededByPlanCode = supersededByPlanCode,
            RemadeFromCode = remadeFromCode,
            RemadeToCode = remadeToCode,
            IsLatestRevision = isLatestRevision,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Lines =
            [
                new PurchasePlanLine
                {
                    PlanCode = code,
                    LineNo = 1,
                    LineType = PurchasePlanLineTypes.Material,
                    MaterialCode = "VT-001",
                    ProductName = "Thép hộp 40x40",
                    Unit = "Cây",
                    Quantity = 10m,
                    OrderedQty = orderedQty,
                    ReceivedQty = receivedQty,
                    DefectQty = defectQty,
                    FactoryIssuedQty = factoryIssuedQty,
                }
            ]
        };
        _db.PurchasePlans.Add(plan);
        await _db.SaveChangesAsync();
        return plan;
    }

    [Theory]
    [InlineData(PurchasePlanStatuses.Draft, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project)]
    [InlineData(PurchasePlanStatuses.PendingL1, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project)]
    [InlineData(PurchasePlanStatuses.PendingL2, PurchasePlanKinds.Adhoc, PurchaseTargetScopes.Project)]
    [InlineData(PurchasePlanStatuses.Approved, PurchasePlanKinds.Plan, PurchaseTargetScopes.Factory)]
    [InlineData(PurchasePlanStatuses.Rejected, PurchasePlanKinds.Adhoc, PurchaseTargetScopes.Factory)]
    [InlineData(PurchasePlanStatuses.Closed, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project)]
    [InlineData(PurchasePlanStatuses.Superseded, PurchasePlanKinds.Plan, PurchaseTargetScopes.Project)]
    public async Task DeleteAsync_AsAdmin_Succeeds_ForUnusedPlanInAnyStatusKindAndScope(
        string status, string kind, string scope)
    {
        _user.SetAdmin();
        var code = $"KHMH-{status.ToUpperInvariant()}";
        await SeedPlanAsync(code, status: status, kind: kind, targetScope: scope);

        var deleted = await _planService.DeleteAsync(code);

        Assert.True(deleted);
        Assert.Null(await _planService.GetByCodeAsync(code));

        var raw = await _db.PurchasePlans.IgnoreQueryFilters().FirstAsync(p => p.Code == code);
        Assert.NotNull(raw.DeletedAt);

        Assert.Empty(_activity.Events);
    }

    [Theory]
    [InlineData(PurchaseOrderApprovalStatuses.Draft, PurchaseOrderPlacementStatuses.NotPlaced)]
    [InlineData(PurchaseOrderApprovalStatuses.Approved, PurchaseOrderPlacementStatuses.Placed)]
    [InlineData(PurchaseOrderApprovalStatuses.Cancelled, PurchaseOrderPlacementStatuses.NotPlaced)]
    public async Task DeleteAsync_AsAdmin_Blocked_WhenAnyNonDeletedPoExists(
        string approvalStatus, string placementStatus)
    {
        _user.SetAdmin();
        await SeedPlanAsync("KHMH-PO-01", status: PurchasePlanStatuses.Approved);
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = $"PO-{approvalStatus}",
            PlanCode = "KHMH-PO-01",
            ProjectCode = "DA-DEL-01",
            OrderDate = new DateOnly(2026, 5, 1),
            ApprovalStatus = approvalStatus,
            OrderPlacementStatus = placementStatus,
        });
        await _db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(
            () => _planService.DeleteAsync("KHMH-PO-01"));
        Assert.Contains("đơn mua hàng", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeleteAsync_AsAdmin_Blocked_WhenWarehouseTransactionExists()
    {
        _user.SetAdmin();
        await SeedPlanAsync("KHMH-TX-01", status: PurchasePlanStatuses.Approved);
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-DEL-01",
            TransactionType = TransactionType.Import,
            PurchasePlanCode = "KHMH-TX-01",
            ApprovalStatus = ApprovalStatus.Draft,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
        });
        await _db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(
            () => _planService.DeleteAsync("KHMH-TX-01"));
        Assert.Contains("phiếu kho", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(1, 0, 0, 0)]
    [InlineData(0, 1, 0, 0)]
    [InlineData(0, 0, 1, 0)]
    [InlineData(0, 0, 0, 1)]
    public async Task DeleteAsync_AsAdmin_Blocked_WhenAnyLineFulfillmentPositive(
        decimal ordered, decimal received, decimal defect, decimal factoryIssued)
    {
        _user.SetAdmin();
        await SeedPlanAsync(
            "KHMH-LINE-01",
            status: PurchasePlanStatuses.Approved,
            orderedQty: ordered,
            receivedQty: received,
            defectQty: defect,
            factoryIssuedQty: factoryIssued);

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(
            () => _planService.DeleteAsync("KHMH-LINE-01"));
        Assert.Contains("đặt hàng, nhận hàng hoặc cấp vật tư", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeleteAsync_AsAdmin_Blocked_WhenChildRevisionOrRemakeExists()
    {
        _user.SetAdmin();
        await SeedPlanAsync("KHMH-REV-P", status: PurchasePlanStatuses.Superseded, supersededByPlanCode: "KHMH-REV-C");
        await SeedPlanAsync("KHMH-REV-C", status: PurchasePlanStatuses.Approved, supersedesPlanCode: "KHMH-REV-P");

        var exRev = await Assert.ThrowsAsync<PurchasingConflictException>(
            () => _planService.DeleteAsync("KHMH-REV-P"));
        Assert.Contains("phiên bản điều chỉnh", exRev.Message, StringComparison.OrdinalIgnoreCase);

        await SeedPlanAsync("KHMH-REM-P", status: PurchasePlanStatuses.Rejected, remadeToCode: "KHMH-REM-C");
        await SeedPlanAsync("KHMH-REM-C", status: PurchasePlanStatuses.Draft, remadeFromCode: "KHMH-REM-P");

        var exRem = await Assert.ThrowsAsync<PurchasingConflictException>(
            () => _planService.DeleteAsync("KHMH-REM-P"));
        Assert.Contains("lập lại", exRem.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeleteAsync_AsNonAdmin_OnlyAllowsUnusedDraft_AndBlocksOtherStatuses()
    {
        _user.SetNonAdmin(["purchasing.plans.update"]);
        await SeedPlanAsync("KHMH-NA-DRAFT", status: PurchasePlanStatuses.Draft);
        await SeedPlanAsync("KHMH-NA-REJ", status: PurchasePlanStatuses.Rejected);
        await SeedPlanAsync("KHMH-NA-APP", status: PurchasePlanStatuses.Approved);
        await SeedPlanAsync("KHMH-NA-L1", status: PurchasePlanStatuses.PendingL1);

        Assert.True(await _planService.DeleteAsync("KHMH-NA-DRAFT"));
        var evt = Assert.Single(_activity.Events);
        Assert.Equal(ActivityActions.PlanDeleted, evt.Action);
        Assert.Equal("KHMH-NA-DRAFT", evt.EntityCode);

        foreach (var blockedCode in new[] { "KHMH-NA-REJ", "KHMH-NA-APP", "KHMH-NA-L1" })
        {
            var ex = await Assert.ThrowsAsync<PurchasingConflictException>(
                () => _planService.DeleteAsync(blockedCode));
            Assert.Equal("Chỉ xóa được kế hoạch ở trạng thái nháp.", ex.Message);
        }
    }

    [Fact]
    public async Task DeleteAsync_AsAdmin_ApprovedRevision_RestoresParentPlanAndClearsEstimateAndRemakeLinks()
    {
        _user.SetAdmin();

        // v1 superseded by approved v2 (both unused)
        await SeedPlanAsync(
            "KHMH-V1",
            status: PurchasePlanStatuses.Superseded,
            supersededByPlanCode: "KHMH-V2",
            revisionNumber: 1,
            isLatestRevision: false);
        await SeedPlanAsync(
            "KHMH-V2",
            status: PurchasePlanStatuses.Approved,
            rootPlanCode: "KHMH-V1",
            supersedesPlanCode: "KHMH-V1",
            revisionNumber: 2,
            isLatestRevision: true);

        // Estimate linked to KHMH-V2
        var est = new PurchaseEstimate
        {
            Id = Guid.NewGuid(),
            Code = "DT-LINK-01",
            ProjectCode = "DA-DEL-01",
            Title = "Dự toán liên kết",
            Status = PurchaseEstimateStatuses.Approved,
            ConvertedPlanCode = "KHMH-V2",
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
            UpdatedById = _user.Id,
            UpdatedByName = _user.Name,
        };
        _db.PurchaseEstimates.Add(est);

        // Rejected plan remade into KHMH-REM-2
        await SeedPlanAsync("KHMH-REJ-1", status: PurchasePlanStatuses.Rejected, remadeToCode: "KHMH-REM-2");
        await SeedPlanAsync("KHMH-REM-2", status: PurchasePlanStatuses.Draft, remadeFromCode: "KHMH-REJ-1");
        await _db.SaveChangesAsync();

        // Delete approved v2
        Assert.True(await _planService.DeleteAsync("KHMH-V2"));

        var restoredV1 = await _db.PurchasePlans.AsNoTracking().FirstAsync(p => p.Code == "KHMH-V1");
        Assert.Equal(PurchasePlanStatuses.Approved, restoredV1.Status);
        Assert.True(restoredV1.IsLatestRevision);
        Assert.Null(restoredV1.SupersededByPlanCode);

        var clearedEstimate = await _db.PurchaseEstimates.AsNoTracking().FirstAsync(e => e.Code == "DT-LINK-01");
        Assert.Null(clearedEstimate.ConvertedPlanCode);

        // Delete remake KHMH-REM-2
        Assert.True(await _planService.DeleteAsync("KHMH-REM-2"));

        var restoredRej = await _db.PurchasePlans.AsNoTracking().FirstAsync(p => p.Code == "KHMH-REJ-1");
        Assert.Null(restoredRej.RemadeToCode);
    }

    [Fact]
    public async Task IsUsedFlag_IsAccurate_InListAsyncAndGetByCodeAsync()
    {
        _user.SetAdmin();

        await SeedPlanAsync("KHMH-FREE", status: PurchasePlanStatuses.Approved);
        await SeedPlanAsync("KHMH-HAS-PO", status: PurchasePlanStatuses.Approved);
        await SeedPlanAsync("KHMH-HAS-TX", status: PurchasePlanStatuses.Approved);
        await SeedPlanAsync("KHMH-HAS-FAC", status: PurchasePlanStatuses.Approved, factoryIssuedQty: 2m);
        await SeedPlanAsync("KHMH-HAS-CHILD", status: PurchasePlanStatuses.Superseded, supersededByPlanCode: "KHMH-CHILD-V2", isLatestRevision: false);
        await SeedPlanAsync("KHMH-CHILD-V2", status: PurchasePlanStatuses.Draft, rootPlanCode: "KHMH-HAS-CHILD", supersedesPlanCode: "KHMH-HAS-CHILD", revisionNumber: 2, isLatestRevision: false);

        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-CAN-1",
            PlanCode = "KHMH-HAS-PO",
            ProjectCode = "DA-DEL-01",
            OrderDate = new DateOnly(2026, 5, 1),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Cancelled,
            OrderPlacementStatus = PurchaseOrderPlacementStatuses.NotPlaced,
        });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-USED-1",
            TransactionType = TransactionType.Import,
            PurchasePlanCode = "KHMH-HAS-TX",
            ApprovalStatus = ApprovalStatus.Pending,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
        });
        await _db.SaveChangesAsync();

        // Flat list
        var flat = await _planService.ListAsync(1, 50, null, null, null, null, null, null, groupByRoot: false);
        var byCode = flat.Items.ToDictionary(i => i.Code);

        Assert.False(byCode["KHMH-FREE"].IsUsed);
        Assert.False(byCode["KHMH-CHILD-V2"].IsUsed);
        Assert.True(byCode["KHMH-HAS-PO"].IsUsed);
        Assert.True(byCode["KHMH-HAS-TX"].IsUsed);
        Assert.True(byCode["KHMH-HAS-FAC"].IsUsed);
        Assert.True(byCode["KHMH-HAS-CHILD"].IsUsed);

        // Grouped list
        var grouped = await _planService.ListAsync(1, 50, null, null, null, null, null, null, groupByRoot: true);
        var groupedByCode = grouped.Items.ToDictionary(i => i.Code);
        Assert.False(groupedByCode["KHMH-FREE"].IsUsed);
        Assert.True(groupedByCode["KHMH-HAS-PO"].IsUsed);
        Assert.True(groupedByCode["KHMH-HAS-TX"].IsUsed);
        Assert.True(groupedByCode["KHMH-HAS-FAC"].IsUsed);

        // Detail endpoint
        Assert.False((await _planService.GetByCodeAsync("KHMH-FREE"))!.IsUsed);
        Assert.True((await _planService.GetByCodeAsync("KHMH-HAS-PO"))!.IsUsed);
        Assert.True((await _planService.GetByCodeAsync("KHMH-HAS-TX"))!.IsUsed);
        Assert.True((await _planService.GetByCodeAsync("KHMH-HAS-FAC"))!.IsUsed);
        Assert.True((await _planService.GetByCodeAsync("KHMH-HAS-CHILD"))!.IsUsed);
    }

    [Fact]
    public async Task ClearAll_SkipsPlansWithWarehouseTxFactoryIssuedOrChildVersions()
    {
        _user.SetAdmin();

        await SeedPlanAsync("KHMH-CLR-FREE", status: PurchasePlanStatuses.Draft);
        await SeedPlanAsync("KHMH-CLR-TX", status: PurchasePlanStatuses.Draft);
        await SeedPlanAsync("KHMH-CLR-FAC", status: PurchasePlanStatuses.Draft, factoryIssuedQty: 1m);
        await SeedPlanAsync("KHMH-CLR-REJ-P", status: PurchasePlanStatuses.Rejected, remadeToCode: "KHMH-CLR-DRAFT-C");
        await SeedPlanAsync("KHMH-CLR-DRAFT-C", status: PurchasePlanStatuses.Draft, remadeFromCode: "KHMH-CLR-REJ-P");

        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-CLR-1",
            TransactionType = TransactionType.Import,
            PurchasePlanCode = "KHMH-CLR-TX",
            ApprovalStatus = ApprovalStatus.Draft,
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
        });
        await _db.SaveChangesAsync();

        var ctrl = new PurchasePlansController(_planService, null!, null!, _db, _user)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var actionResult = await ctrl.ClearAll(CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var res = Assert.IsType<AdminClearResultDto>(ok.Value);

        // Deleted: KHMH-CLR-FREE and KHMH-CLR-DRAFT-C (2). Skipped: TX, FAC, REJ-P (3).
        Assert.Equal(5, res.TotalProcessed);
        Assert.Equal(2, res.HardDeletedCount);
        Assert.Equal(3, res.SoftDeletedCount);

        Assert.Null(await _db.PurchasePlans.FirstOrDefaultAsync(p => p.Code == "KHMH-CLR-FREE"));
        Assert.Null(await _db.PurchasePlans.FirstOrDefaultAsync(p => p.Code == "KHMH-CLR-DRAFT-C"));
        Assert.NotNull(await _db.PurchasePlans.FirstOrDefaultAsync(p => p.Code == "KHMH-CLR-TX"));
        Assert.NotNull(await _db.PurchasePlans.FirstOrDefaultAsync(p => p.Code == "KHMH-CLR-FAC"));

        var survivingParent = await _db.PurchasePlans.FirstAsync(p => p.Code == "KHMH-CLR-REJ-P");
        Assert.Null(survivingParent.RemadeToCode);
    }

    private sealed class MutableUser : ICurrentUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Email => "test@namviet.vn";
        public string Name => "Admin Test";
        public string EmployeeCode => "NV-ADMIN";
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

    private sealed class RecordingActivityWriter : IActivityEventWriter
    {
        public List<ActivityEventWriteRequest> Events { get; } = [];

        public Task WriteAsync(ActivityEventWriteRequest request, CancellationToken ct = default)
        {
            Events.Add(request);
            return Task.CompletedTask;
        }
    }
}
