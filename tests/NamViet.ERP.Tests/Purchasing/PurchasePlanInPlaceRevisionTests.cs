using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class PurchasePlanInPlaceRevisionTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new();
    private readonly PurchasePlanService _planService;
    private readonly PurchaseOrderService _orderService;

    public PurchasePlanInPlaceRevisionTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"plan-inplace-rev-{Guid.NewGuid():N}")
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
        _db.Projects.Add(new Project { ProjectCode = "DA-IP-01", ProjectName = "Dự án In-Place Revision" });
        _db.MaterialCategories.Add(new MaterialCategory
        {
            Id = 1,
            Name = "Thép kết cấu",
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
            ProjectCode: "DA-IP-01",
            Note: "Kế hoạch gốc",
            Kind: kind,
            Lines: lines));

        await _planService.SubmitAsync(created.Code);
        await _planService.ApproveL1Async(created.Code);
        return (await _planService.ApproveL2Async(created.Code))!;
    }

    private async Task<PurchaseOrderDetailDto> CreateDraftPoAsync(
        string planCode,
        params (int PlanLineId, decimal Qty, decimal UnitPrice)[] lines)
    {
        return await _orderService.CreateAsync(new CreatePurchaseOrderRequest(
            PlanCode: planCode,
            SupplierId: 1,
            OrderDate: new DateOnly(2026, 12, 10),
            Note: "PO kiểm thử",
            Lines: lines.Select(l => new CreatePurchaseOrderLineRequest(l.PlanLineId, l.Qty, l.UnitPrice, null, null)).ToList(),
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["OTHER"])]));
    }

    private async Task<PurchaseOrderDetailDto> CreateApproveAndPlacePoAsync(
        string planCode,
        int planLineId,
        decimal qty,
        decimal unitPrice)
    {
        var po = await CreateDraftPoAsync(planCode, (planLineId, qty, unitPrice));
        await _orderService.SubmitAsync(po.Code);
        await _orderService.ApproveL1Async(po.Code);
        await _orderService.ApproveL2Async(po.Code);
        return (await _orderService.PlaceAsync(po.Code))!;
    }

    [Fact]
    public async Task Khmh_InPlaceRevision_AutoSeedsV1_KeepsSameCode_PreservesLineId_AndBumpsCurrentRevisionNumber()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);

        var lineAId = plan.Lines.First(l => l.MaterialCode == "MAT-A").Id;
        var originalCode = plan.Code;

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Điều chỉnh khối lượng")))!;
        Assert.Equal(2, rev.RevisionNumber);
        Assert.Equal(PurchasePlanRevisionStatuses.Draft, rev.Status);

        var allRevs = (await _planService.ListRevisionsAsync(plan.Code))!;
        Assert.Equal(2, allRevs.Count);
        Assert.Contains(allRevs, r => r.RevisionNumber == 1 && r.Status == PurchasePlanRevisionStatuses.Approved);

        // Cannot open a second concurrent revision.
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Trùng")));

        // Modify line A, remove line B, add line C.
        var updated = (await _planService.UpdateRevisionAsync(
            plan.Code,
            rev.Id,
            new UpdatePurchasePlanRevisionRequest(
                Reason: "Tăng thép H200, bỏ bulong, thêm bản mã",
                Note: "Ghi chú v2",
                Lines:
                [
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: lineAId,
                        MaterialCode: "MAT-A",
                        ProductName: "Thép H200",
                        Unit: "cây",
                        Quantity: 15m,
                        BudgetUnitPrice: 110000m),
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: null,
                        MaterialCode: "MAT-C",
                        ProductName: "Bản mã thép 10mm",
                        Unit: "tấm",
                        Quantity: 8m,
                        BudgetUnitPrice: 80000m),
                ])))!;

        Assert.Equal(15m * 110000m + 8m * 80000m, updated.BudgetTotal);
        Assert.Contains(updated.DiffLines, d => d.ChangeType == PurchasePlanRevisionChangeTypes.Modified && d.PlanLineId == lineAId);
        Assert.Contains(updated.DiffLines, d => d.ChangeType == PurchasePlanRevisionChangeTypes.Removed && d.MaterialCode == "MAT-B");
        Assert.Contains(updated.DiffLines, d => d.ChangeType == PurchasePlanRevisionChangeTypes.Added && d.MaterialCode == "MAT-C");

        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(plan.Code, rev.Id);
        var approvedRev = (await _planService.ApproveRevisionL2Async(plan.Code, rev.Id))!;

        Assert.Equal(PurchasePlanRevisionStatuses.Approved, approvedRev.Status);

        var reloaded = (await _planService.GetByCodeAsync(originalCode))!;
        Assert.Equal(originalCode, reloaded.Code);
        Assert.Equal(2, reloaded.CurrentRevisionNumber);
        Assert.Equal("Ghi chú v2", reloaded.Note);
        Assert.Equal(2, reloaded.Lines.Count);

        var reloadedLineA = reloaded.Lines.First(l => l.MaterialCode == "MAT-A");
        Assert.Equal(lineAId, reloadedLineA.Id);
        Assert.Equal(15m, reloadedLineA.Quantity);
        Assert.Equal(110000m, reloadedLineA.BudgetUnitPrice);
        Assert.Equal(1650000m, reloadedLineA.BudgetAmount);
        Assert.Contains(reloaded.Lines, l => l.MaterialCode == "MAT-C" && l.Quantity == 8m);
        Assert.DoesNotContain(reloaded.Lines, l => l.MaterialCode == "MAT-B");
    }

    [Fact]
    public async Task DeleteLineReferencedByCancelledPo_SeversPlanLineIdFk_AndRetainsPoSnapshot()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);

        var lineA = plan.Lines.First(l => l.MaterialCode == "MAT-A");
        var lineB = plan.Lines.First(l => l.MaterialCode == "MAT-B");

        var po = await CreateApproveAndPlacePoAsync(plan.Code, lineB.Id, 5m, 52000m);
        await _orderService.CancelAsync(po.Code, "Hủy để điều chỉnh KHMH");

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Bỏ dòng đã hủy PO")))!;
        await _planService.UpdateRevisionAsync(
            plan.Code,
            rev.Id,
            new UpdatePurchasePlanRevisionRequest(
                Reason: "Bỏ bulong sau khi hủy PO",
                Note: null,
                Lines:
                [
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: lineA.Id,
                        MaterialCode: "MAT-A",
                        ProductName: "Thép H200",
                        Unit: "cây",
                        Quantity: 10m,
                        BudgetUnitPrice: 100000m),
                ]));

        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(plan.Code, rev.Id);
        await _planService.ApproveRevisionL2Async(plan.Code, rev.Id);

        // Cancelled PO item must have PlanLineId = null and keep its snapshot intact.
        var poItem = await _db.PurchaseOrderItems.AsNoTracking().SingleAsync(i => i.PoCode == po.Code);
        Assert.Null(poItem.PlanLineId);
        Assert.Equal("MAT-B", poItem.MaterialCode);
        Assert.Equal("Bulong neo M20", poItem.Name);
        Assert.Equal(5m, poItem.Ordered);
        Assert.Equal(52000m, poItem.PoPrice);

        var reloadedPlan = (await _planService.GetByCodeAsync(plan.Code))!;
        Assert.Single(reloadedPlan.Lines);
        Assert.Equal(lineA.Id, reloadedPlan.Lines[0].Id);
        Assert.Equal(2, reloadedPlan.CurrentRevisionNumber);
    }

    [Fact]
    public async Task RaceCondition_PoPlacedWhileRevisionPendingL2_BlocksApproveL2()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);

        var lineA = plan.Lines.First(l => l.MaterialCode == "MAT-A");
        var lineB = plan.Lines.First(l => l.MaterialCode == "MAT-B");

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Bỏ bulong")))!;
        await _planService.UpdateRevisionAsync(
            plan.Code,
            rev.Id,
            new UpdatePurchasePlanRevisionRequest(
                Reason: "Bỏ bulong",
                Note: null,
                Lines:
                [
                    new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 10m, BudgetUnitPrice: 100000m),
                ]));
        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(plan.Code, rev.Id);

        // Concurrent PO placed on line B before L2 approval.
        await CreateApproveAndPlacePoAsync(plan.Code, lineB.Id, 2m, 50000m);

        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _planService.ApproveRevisionL2Async(plan.Code, rev.Id));

        var reloadedPlan = (await _planService.GetByCodeAsync(plan.Code))!;
        Assert.Equal(2, reloadedPlan.Lines.Count);
        Assert.Equal(1, reloadedPlan.CurrentRevisionNumber);
    }

    [Fact]
    public async Task DraftPo_OnDeletedLine_RemovesItemAndRecalcsTotal_OrBlocksIfEmpty()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);

        var lineA = plan.Lines.First(l => l.MaterialCode == "MAT-A");
        var lineB = plan.Lines.First(l => l.MaterialCode == "MAT-B");

        var draftPo = await CreateDraftPoAsync(plan.Code, (lineA.Id, 4m, 100000m), (lineB.Id, 3m, 50000m));
        Assert.Equal(550000m, draftPo.TotalAmount);

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Bỏ bulong")))!;
        await _planService.UpdateRevisionAsync(
            plan.Code,
            rev.Id,
            new UpdatePurchasePlanRevisionRequest(
                Reason: "Bỏ bulong",
                Note: null,
                Lines:
                [
                    new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 10m, BudgetUnitPrice: 100000m),
                ]));
        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(plan.Code, rev.Id);
        await _planService.ApproveRevisionL2Async(plan.Code, rev.Id);

        var updatedPo = await _db.PurchaseOrders.Include(o => o.Items).AsNoTracking().SingleAsync(o => o.Code == draftPo.Code);
        Assert.Single(updatedPo.Items);
        Assert.Equal(400000m, updatedPo.TotalAmount);

        // Now create another plan where deleting line B would leave the draft PO empty.
        var plan2 = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);
        var p2A = plan2.Lines.First(l => l.MaterialCode == "MAT-A");
        var p2B = plan2.Lines.First(l => l.MaterialCode == "MAT-B");
        var singleLineDraftPo = await CreateDraftPoAsync(plan2.Code, (p2B.Id, 2m, 50000m));

        var rev2 = (await _planService.CreateRevisionAsync(plan2.Code, new CreatePurchasePlanRevisionRequest("Bỏ bulong")))!;
        await _planService.UpdateRevisionAsync(
            plan2.Code,
            rev2.Id,
            new UpdatePurchasePlanRevisionRequest(
                Reason: "Bỏ bulong",
                Note: null,
                Lines:
                [
                    new UpdatePurchasePlanRevisionLineRequest(p2A.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 10m, BudgetUnitPrice: 100000m),
                ]));
        await _planService.SubmitRevisionAsync(plan2.Code, rev2.Id);
        await _planService.ApproveRevisionL1Async(plan2.Code, rev2.Id);

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _planService.ApproveRevisionL2Async(plan2.Code, rev2.Id));
        Assert.Contains(singleLineDraftPo.Code, ex.Message);
    }

    [Fact]
    public async Task LocksMaterialCodeAndLineType_AndBlocksQtyBelowOrderedPlusFactoryIssued()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);
        var lineA = plan.Lines[0];

        // Place PO for 4 and simulate FactoryIssuedQty = 2 (floor = 6).
        await CreateApproveAndPlacePoAsync(plan.Code, lineA.Id, 4m, 100000m);
        var entityLine = await _db.PurchasePlanLines.SingleAsync(l => l.Id == lineA.Id);
        entityLine.FactoryIssuedQty = 2m;
        await _db.SaveChangesAsync();

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Test guards")))!;

        // Changing MaterialCode must fail.
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
                Reason: "Đổi mã",
                Note: null,
                Lines: [new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-B", ProductName: "Bulong", Unit: "bộ", Quantity: 10m)])));

        // Changing LineType must fail.
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
                Reason: "Đổi loại",
                Note: null,
                Lines: [new UpdatePurchasePlanRevisionLineRequest(lineA.Id, LineType: PurchasePlanLineTypes.Service, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 10m)])));

        // Reducing quantity below OrderedQty (4) + FactoryIssuedQty (2) = 6 must fail.
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
                Reason: "Giảm SL quá mức",
                Note: null,
                Lines: [new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 5m, BudgetUnitPrice: 100000m)])));

        // Setting quantity == 6 succeeds.
        var ok = (await _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
            Reason: "Giảm SL về sàn 6",
            Note: null,
            Lines: [new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 6m, BudgetUnitPrice: 100000m)])))!;
        Assert.Equal(6m, ok.Lines[0].Quantity);
    }

    [Fact]
    public async Task RejectAndDeleteRevision_LeavesPlanUntouched()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);
        var lineA = plan.Lines[0];

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Thay đổi tạm")))!;
        await _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
            Reason: "Tăng SL",
            Note: "Note nháp",
            Lines: [new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 20m, BudgetUnitPrice: 100000m)]));
        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        var rejected = (await _planService.RejectRevisionAsync(plan.Code, rev.Id, "Chưa hợp lý"))!;
        Assert.Equal(PurchasePlanRevisionStatuses.Rejected, rejected.Status);
        Assert.Equal("Chưa hợp lý", rejected.RejectReason);

        var deleted = await _planService.DeleteRevisionAsync(plan.Code, rev.Id);
        Assert.True(deleted);

        var reloaded = (await _planService.GetByCodeAsync(plan.Code))!;
        Assert.Equal(1, reloaded.CurrentRevisionNumber);
        Assert.Equal(10m, reloaded.Lines[0].Quantity);
        Assert.Equal("Kế hoạch gốc", reloaded.Note);
    }

    [Fact]
    public async Task Mhps_FullInPlaceRevisionFlow_CancelPoDeleteLineAddLine_KeepsSameCode()
    {
        var mhps = await CreateAndApprovePlanAsync(PurchasePlanKinds.Adhoc,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 5m, BudgetUnitPrice: 100000m, BudgetAmount: 500000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 3m, BudgetUnitPrice: 50000m, BudgetAmount: 150000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);
        Assert.StartsWith("MHPS-", mhps.Code);

        var lineA = mhps.Lines.First(l => l.MaterialCode == "MAT-A");
        var lineB = mhps.Lines.First(l => l.MaterialCode == "MAT-B");

        var po = await CreateApproveAndPlacePoAsync(mhps.Code, lineB.Id, 3m, 50000m);
        await _orderService.CancelAsync(po.Code, "Hủy để điều chỉnh KHMH");

        var rev = (await _planService.CreateRevisionAsync(mhps.Code, new CreatePurchasePlanRevisionRequest("Điều chỉnh MHPS")))!;
        await _planService.UpdateRevisionAsync(mhps.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
            Reason: "Hủy bulong, thêm bản mã",
            Note: null,
            Lines:
            [
                new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 7m, BudgetUnitPrice: 100000m),
                new UpdatePurchasePlanRevisionLineRequest(null, MaterialCode: "MAT-C", ProductName: "Bản mã thép 10mm", Unit: "tấm", Quantity: 4m, BudgetUnitPrice: 80000m),
            ]));
        await _planService.SubmitRevisionAsync(mhps.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(mhps.Code, rev.Id);
        await _planService.ApproveRevisionL2Async(mhps.Code, rev.Id);

        var reloaded = (await _planService.GetByCodeAsync(mhps.Code))!;
        Assert.Equal(mhps.Code, reloaded.Code);
        Assert.Equal(2, reloaded.CurrentRevisionNumber);
        Assert.Equal(2, reloaded.Lines.Count);
        Assert.Equal(lineA.Id, reloaded.Lines.First(l => l.MaterialCode == "MAT-A").Id);
        Assert.Contains(reloaded.Lines, l => l.MaterialCode == "MAT-C" && l.Quantity == 4m);
        Assert.DoesNotContain(reloaded.Lines, l => l.MaterialCode == "MAT-B");
    }

    [Fact]
    public async Task ApproveRevisionL2_SyncsPurchaseEstimateVersion_AndKeepsSameConvertedPlanCode()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);
        var lineA = plan.Lines[0];

        var est = new PurchaseEstimate
        {
            Id = Guid.NewGuid(),
            Code = "DT-0001",
            ProjectCode = "DA-IP-01",
            Title = "Dự toán kiểm thử",
            CurrentVersion = 1,
            Status = PurchaseEstimateStatuses.Approved,
            ConvertedPlanCode = plan.Code,
            CreatedById = Guid.NewGuid(),
            CreatedByName = "Tester",
            UpdatedById = Guid.NewGuid(),
            UpdatedByName = "Tester",
        };
        var estV1 = new PurchaseEstimateVersion
        {
            Id = Guid.NewGuid(),
            EstimateId = est.Id,
            VersionNumber = 1,
            UpdatedById = est.CreatedById,
            UpdatedByName = "Tester",
        };
        estV1.Lines.Add(new PurchaseEstimateLine
        {
            Id = Guid.NewGuid(),
            VersionId = estV1.Id,
            MaterialCode = "MAT-A",
            MaterialName = "Thép H200",
            Unit = "cây",
            OldQty = 0m,
            NewQty = 10m,
            EstimateUnitPrice = 100000m,
        });
        est.Versions.Add(estV1);
        _db.PurchaseEstimates.Add(est);
        await _db.SaveChangesAsync();

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Điều chỉnh dự toán")))!;
        await _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
            Reason: "Tăng SL từ 10 lên 14",
            Note: null,
            Lines:
            [
                new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 14m, BudgetUnitPrice: 105000m),
            ]));
        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(plan.Code, rev.Id);
        await _planService.ApproveRevisionL2Async(plan.Code, rev.Id);

        var updatedEst = await _db.PurchaseEstimates
            .Include(e => e.Versions)
                .ThenInclude(v => v.Lines)
            .AsNoTracking()
            .SingleAsync(e => e.Id == est.Id);

        Assert.Equal(2, updatedEst.CurrentVersion);
        Assert.Equal(plan.Code, updatedEst.ConvertedPlanCode);
        var v2 = updatedEst.Versions.Single(v => v.VersionNumber == 2);
        var v2Line = Assert.Single(v2.Lines);
        Assert.Equal(10m, v2Line.OldQty);
        Assert.Equal(14m, v2Line.NewQty);
        Assert.Equal(105000m, v2Line.EstimateUnitPrice);
    }

    public void Dispose() => _db.Dispose();
}
