using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class PurchasePlanRevisionLiveExecutionTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new();
    private readonly PurchasePlanService _planService;
    private readonly PurchaseOrderService _orderService;

    public PurchasePlanRevisionLiveExecutionTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"planrev-live-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);

        _planService = new PurchasePlanService(
            _db,
            new PurchasePlanCodeGenerator(_db),
            _user,
            new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator());

        _orderService = new PurchaseOrderService(
            _db,
            new PurchaseOrderCodeGenerator(_db),
            _planService,
            _user,
            new FakeActivityEventWriter(),
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(),
            new UpdatePurchaseOrderRequestValidator());

        SeedMasterData();
    }

    private void SeedMasterData()
    {
        _db.Projects.Add(new Project { ProjectCode = "DA-LIVE-01", ProjectName = "Dự án Live Sync" });
        _db.MaterialCategories.Add(new MaterialCategory
        {
            Id = 1,
            Name = "Thép hình",
            Code = "CAT-THEP",
            IsActive = true,
            Level = 1,
        });
        _db.Materials.AddRange(
            new Material { MaterialCode = "MAT-A", MaterialName = "Thép H200", Unit = "cây", CategoryId = 1, IsActive = true },
            new Material { MaterialCode = "MAT-B", MaterialName = "Bulong neo M20", Unit = "bộ", CategoryId = 1, IsActive = true },
            new Material { MaterialCode = "MAT-C", MaterialName = "Bản mã thép 10mm", Unit = "tấm", CategoryId = 1, IsActive = true });
        _db.Suppliers.Add(new Supplier
        {
            Id = 1,
            SupplierCode = "NCC-01",
            SupplierName = "NCC Thép Miền Nam",
            ApprovalStatus = SupplierApprovalStatuses.Approved,
            MaxDebtDays = 30,
        });
        _db.SaveChanges();
    }

    private async Task<PurchasePlanDetailDto> CreateAndApprovePlanAsync(
        string kind,
        List<CreatePurchasePlanLineRequest> lines)
    {
        var created = await _planService.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: "DA-LIVE-01",
            Note: "Kế hoạch kiểm thử",
            Kind: kind,
            Lines: lines));

        await _planService.SubmitAsync(created.Code);
        await _planService.ApproveL1Async(created.Code);
        return (await _planService.ApproveL2Async(created.Code))!;
    }

    private async Task<PurchaseOrderDetailDto> CreateApproveAndPlacePoAsync(
        string planCode,
        int planLineId,
        decimal qty,
        decimal unitPrice)
    {
        var po = await _orderService.CreateAsync(new CreatePurchaseOrderRequest(
            PlanCode: planCode,
            SupplierId: 1,
            OrderDate: new DateOnly(2026, 12, 1),
            Note: "PO kiểm thử",
            Lines: [new CreatePurchaseOrderLineRequest(planLineId, qty, unitPrice, null, null)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["OTHER"])]));

        await _orderService.SubmitAsync(po.Code);
        await _orderService.ApproveL1Async(po.Code);
        await _orderService.ApproveL2Async(po.Code);
        return (await _orderService.PlaceAsync(po.Code))!;
    }

    [Fact]
    public async Task Khmh_ReviseThenCancelPo_ShowsZeroOrdered_AllowsDeleteAndAddNewLine_AndApproves()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);

        var lineA = plan.Lines.First(l => l.MaterialCode == "MAT-A");
        var lineB = plan.Lines.First(l => l.MaterialCode == "MAT-B");

        var po = await CreateApproveAndPlacePoAsync(plan.Code, lineA.Id, 4m, 95000m);

        // Revise while PO is placed -> revision snapshots OrderedQty = 4
        var rev = await _planService.ReviseAsync(plan.Code);
        Assert.Equal(4m, rev.Lines.First(l => l.SourcePlanLineId == lineA.Id).OrderedQty);

        // Cancel PO -> active line OrderedQty drops to 0
        await _orderService.CancelAsync(po.Code, "NCC hết hàng");

        // Revision GET shows live OrderedQty = 0
        var revAfterCancel = await _planService.GetByCodeAsync(rev.Code);
        Assert.NotNull(revAfterCancel);
        var revLineA = revAfterCancel.Lines.First(l => l.SourcePlanLineId == lineA.Id);
        Assert.Equal(0m, revLineA.OrderedQty);
        Assert.Equal(10m, revLineA.RemainingOrderableQty);

        // Delete cancelled line A, keep line B, and add new line C (SourcePlanLineId == null)
        var updated = await _planService.UpdateAsync(rev.Code, new UpdatePurchasePlanRequest(
            Note: "Hủy dòng A, thêm dòng C",
            Status: null,
            Lines:
            [
                new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SourcePlanLineId: lineB.Id),
                new CreatePurchasePlanLineRequest("MAT-C", "Bản mã thép 10mm", "tấm", 8m, BudgetUnitPrice: 75000m, BudgetAmount: 600000m, SourcePlanLineId: null),
            ]));

        Assert.NotNull(updated);
        Assert.Equal(2, updated.Lines.Count);
        Assert.DoesNotContain(updated.Lines, l => l.MaterialCode == "MAT-A");
        var newLineC = updated.Lines.First(l => l.MaterialCode == "MAT-C");
        Assert.Null(newLineC.SourcePlanLineId);
        Assert.Equal(0m, newLineC.OrderedQty);
        Assert.Equal(0m, newLineC.ReceivedQty);
        Assert.Equal(0m, newLineC.DefectQty);
        Assert.Equal(0m, newLineC.FactoryIssuedQty);

        await _planService.SubmitAsync(rev.Code);
        await _planService.ApproveL1Async(rev.Code);
        var approvedRev = await _planService.ApproveL2Async(rev.Code);

        Assert.NotNull(approvedRev);
        Assert.Equal(PurchasePlanStatuses.Approved, approvedRev.Status);
        Assert.True(approvedRev.IsLatestRevision);
        Assert.Equal(2, approvedRev.Lines.Count);
    }

    [Fact]
    public async Task Khmh_RaceCondition_PoPlacedWhileRevisionPending_BlocksApproveL2()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);

        var lineA = plan.Lines.First(l => l.MaterialCode == "MAT-A");
        var lineB = plan.Lines.First(l => l.MaterialCode == "MAT-B");

        // Create revision and delete lineA while active plan still has OrderedQty = 0
        var rev = await _planService.ReviseAsync(plan.Code);
        await _planService.UpdateAsync(rev.Code, new UpdatePurchasePlanRequest(
            Note: "Xóa dòng A",
            Status: null,
            Lines:
            [
                new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SourcePlanLineId: lineB.Id),
            ]));

        await _planService.SubmitAsync(rev.Code);
        await _planService.ApproveL1Async(rev.Code);

        // Concurrently place a PO on lineA of the active plan while revision is PendingL2
        await CreateApproveAndPlacePoAsync(plan.Code, lineA.Id, 3m, 98000m);

        // ApproveL2 MUST reject because lineA was deleted in revision but now has OrderedQty = 3 on active plan
        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(
            () => _planService.ApproveL2Async(rev.Code));
        Assert.Contains("Thép H200", ex.Message);

        var revStillPending = await _db.PurchasePlans.AsNoTracking().FirstAsync(p => p.Code == rev.Code);
        Assert.Equal(PurchasePlanStatuses.PendingL2, revStillPending.Status);
    }

    [Fact]
    public async Task Khmh_ReviseAndUpdate_PreserveFactoryIssuedQty()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m),
        ]);

        var lineAId = plan.Lines[0].Id;
        var dbLine = await _db.PurchasePlanLines.FirstAsync(l => l.Id == lineAId);
        dbLine.FactoryIssuedQty = 3m;
        dbLine.OrderedQty = 2m;
        dbLine.ReceivedQty = 1m;
        await _db.SaveChangesAsync();

        var rev = await _planService.ReviseAsync(plan.Code);
        var revLine = Assert.Single(rev.Lines);
        Assert.Equal(3m, revLine.FactoryIssuedQty);
        Assert.Equal(2m, revLine.OrderedQty);
        Assert.Equal(1m, revLine.ReceivedQty);
        Assert.Equal(5m, revLine.RemainingOrderableQty);

        var updated = await _planService.UpdateAsync(rev.Code, new UpdatePurchasePlanRequest(
            Note: "Tăng SL lên 12",
            Status: null,
            Lines:
            [
                new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 12m, BudgetUnitPrice: 100000m, BudgetAmount: 1200000m, SourcePlanLineId: lineAId),
            ]));

        Assert.NotNull(updated);
        var updatedLine = Assert.Single(updated.Lines);
        Assert.Equal(3m, updatedLine.FactoryIssuedQty);
        Assert.Equal(2m, updatedLine.OrderedQty);
        Assert.Equal(1m, updatedLine.ReceivedQty);
        Assert.Equal(7m, updatedLine.RemainingOrderableQty);
    }

    [Fact]
    public async Task Mhps_FullFlow_ReviseThenCancelPo_AllowsDeleteAndAddLine_AndApproves()
    {
        var mhps = await CreateAndApprovePlanAsync(PurchasePlanKinds.Adhoc,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 6m, BudgetUnitPrice: 100000m, BudgetAmount: 600000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);
        Assert.Equal(PurchasePlanKinds.Adhoc, mhps.Kind);

        var lineA = Assert.Single(mhps.Lines);
        var po = await CreateApproveAndPlacePoAsync(mhps.Code, lineA.Id, 6m, 99000m);

        var rev = await _planService.ReviseAsync(mhps.Code);
        Assert.Equal(PurchasePlanKinds.Adhoc, rev.Kind);
        Assert.Equal(6m, Assert.Single(rev.Lines).OrderedQty);

        await _orderService.CancelAsync(po.Code, "Thay đổi vật tư phát sinh");

        var revAfterCancel = await _planService.GetByCodeAsync(rev.Code);
        Assert.NotNull(revAfterCancel);
        Assert.Equal(0m, Assert.Single(revAfterCancel.Lines).OrderedQty);

        var updated = await _planService.UpdateAsync(rev.Code, new UpdatePurchasePlanRequest(
            Note: "Thay MAT-A bằng MAT-C",
            Status: null,
            Lines:
            [
                new CreatePurchasePlanLineRequest("MAT-C", "Bản mã thép 10mm", "tấm", 4m, BudgetUnitPrice: 70000m, BudgetAmount: 280000m, SourcePlanLineId: null),
            ]));

        Assert.NotNull(updated);
        var newLine = Assert.Single(updated.Lines);
        Assert.Equal("MAT-C", newLine.MaterialCode);
        Assert.Equal(0m, newLine.OrderedQty);

        await _planService.SubmitAsync(rev.Code);
        await _planService.ApproveL1Async(rev.Code);
        var approved = await _planService.ApproveL2Async(rev.Code);

        Assert.NotNull(approved);
        Assert.Equal(PurchasePlanStatuses.Approved, approved.Status);
        Assert.True(approved.IsLatestRevision);
        Assert.Equal(PurchasePlanKinds.Adhoc, approved.Kind);
    }

    [Fact]
    public async Task UnapprovePo_WhileDraftRevisionExists_ReflectsZeroOrdered_AndAllowsDeleteLine()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);

        var lineA = plan.Lines.First(l => l.MaterialCode == "MAT-A");
        var lineB = plan.Lines.First(l => l.MaterialCode == "MAT-B");

        var po = await CreateApproveAndPlacePoAsync(plan.Code, lineA.Id, 5m, 95000m);
        var rev = await _planService.ReviseAsync(plan.Code);
        Assert.Equal(5m, rev.Lines.First(l => l.SourcePlanLineId == lineA.Id).OrderedQty);

        // Admin unapproves placed PO
        _user.Roles = ["admin"];
        await _orderService.UnapproveAsync(po.Code);

        var revAfterUnapprove = await _planService.GetByCodeAsync(rev.Code);
        Assert.NotNull(revAfterUnapprove);
        Assert.Equal(0m, revAfterUnapprove.Lines.First(l => l.SourcePlanLineId == lineA.Id).OrderedQty);

        // Now deleting lineA in draft revision succeeds
        var updated = await _planService.UpdateAsync(rev.Code, new UpdatePurchasePlanRequest(
            Note: "Xóa dòng A sau khi hủy duyệt PO",
            Status: null,
            Lines:
            [
                new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SourcePlanLineId: lineB.Id),
            ]));

        Assert.NotNull(updated);
        Assert.Single(updated.Lines);
        Assert.Equal("MAT-B", updated.Lines[0].MaterialCode);
    }

    [Fact]
    public async Task StalePersistedRevisionSnapshot_GetByCodeAndUpdate_OverlayLiveSourceLine()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);

        var lineA = plan.Lines.First(l => l.MaterialCode == "MAT-A");
        var lineB = plan.Lines.First(l => l.MaterialCode == "MAT-B");

        var rev = await _planService.ReviseAsync(plan.Code);

        // Simulate legacy stale snapshot row on DB where revision still has OrderedQty = 5 while active source has OrderedQty = 0
        var revLineAEntity = await _db.PurchasePlanLines
            .FirstAsync(l => l.PlanCode == rev.Code && l.SourcePlanLineId == lineA.Id);
        revLineAEntity.OrderedQty = 5m;
        await _db.SaveChangesAsync();

        var detail = await _planService.GetByCodeAsync(rev.Code);
        Assert.NotNull(detail);
        var overlayLine = detail.Lines.First(l => l.SourcePlanLineId == lineA.Id);
        Assert.Equal(0m, overlayLine.OrderedQty);
        Assert.Equal(10m, overlayLine.RemainingOrderableQty);

        var updated = await _planService.UpdateAsync(rev.Code, new UpdatePurchasePlanRequest(
            Note: "Xóa dòng A có snapshot cũ",
            Status: null,
            Lines:
            [
                new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SourcePlanLineId: lineB.Id),
            ]));

        Assert.NotNull(updated);
        Assert.Single(updated.Lines);
        Assert.Equal("MAT-B", updated.Lines[0].MaterialCode);
    }

    public void Dispose() => _db.Dispose();
}
