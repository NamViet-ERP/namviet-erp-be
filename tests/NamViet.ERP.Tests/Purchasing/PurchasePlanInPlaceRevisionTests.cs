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
        _db.MaterialCategories.AddRange(
            new MaterialCategory
            {
                Id = 1,
                Name = "Thép kết cấu",
                Code = "CAT-THEP",
                IsActive = true,
                Level = 1,
            },
            new MaterialCategory
            {
                Id = 2,
                Name = "Thép hình",
                Code = "GRP-THEP-HINH",
                ParentId = 1,
                IsActive = true,
                Level = 2,
            });
        _db.Materials.AddRange(
            new Material { MaterialCode = "MAT-A", MaterialName = "Thép H200", Unit = "cây", CategoryId = 1, IsActive = true },
            new Material { MaterialCode = "MAT-B", MaterialName = "Bulong neo M20", Unit = "bộ", CategoryId = 1, IsActive = true },
            new Material { MaterialCode = "MAT-C", MaterialName = "Bản mã thép 10mm", Unit = "tấm", CategoryId = 2, IsActive = true });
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

    [Fact]
    public async Task ApproveRevisionL2_PersistsProposalAndSelectedStages_AndUpdatesTotals()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest(
                "MAT-A", "Thép H200", "cây", 10m,
                BudgetUnitPrice: 100000m, BudgetAmount: 1000000m,
                SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);
        var lineA = plan.Lines[0];

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Bổ sung giá đề xuất & chọn NCC")))!;
        await _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
            Reason: "Thêm dòng mới đầy đủ 3 giai đoạn giá",
            Note: null,
            Lines:
            [
                new UpdatePurchasePlanRevisionLineRequest(
                    PlanLineId: lineA.Id,
                    MaterialCode: "MAT-A",
                    ProductName: "Thép H200",
                    Unit: "cây",
                    Quantity: 10m,
                    BudgetUnitPrice: 100000m,
                    ProposalUnitPrice: 98000m,
                    ProposalSupplierName: "NCC Đề Xuất A",
                    ProposalNote: "Báo giá A",
                    ProposalStatus: "approved",
                    SelectedUnitPrice: 97000m,
                    SelectedSupplierName: "NCC Thép Miền Nam",
                    SelectionReason: "Giá tốt nhất"),
                new UpdatePurchasePlanRevisionLineRequest(
                    PlanLineId: null,
                    MaterialCode: "MAT-C",
                    ProductName: "Bản mã thép 10mm",
                    Unit: "tấm",
                    Quantity: 5m,
                    KgPerUnit: 2m,
                    BudgetUnitPrice: 50000m,
                    ProposalKgPerUnit: 2m,
                    ProposalUnitPrice: 48000m,
                    ProposalSupplierName: "NCC Đề Xuất C",
                    ProposalNote: "Giao nhanh",
                    ProposalStatus: "approved",
                    PurchaseKgPerUnit: 2m,
                    PurchaseUnitPrice: 47500m,
                    PurchaseSupplierName: "NCC Mua C",
                    PurchaseNote: "Chốt đơn",
                    SelectedUnitPrice: 47000m,
                    SelectedKgPerUnit: 2m,
                    SelectedSupplierName: "NCC Chọn C",
                    SelectionReason: "Đạt chuẩn CO/CQ"),
            ]));

        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(plan.Code, rev.Id);
        await _planService.ApproveRevisionL2Async(plan.Code, rev.Id);

        var reloaded = (await _planService.GetByCodeAsync(plan.Code))!;
        Assert.Equal(2, reloaded.Lines.Count);

        var newLine = reloaded.Lines.Single(l => l.MaterialCode == "MAT-C");
        Assert.Equal(2m, newLine.ProposalKgPerUnit);
        Assert.Equal(48000m, newLine.ProposalUnitPrice);
        Assert.Equal(5m * 2m * 48000m, newLine.ProposalAmount);
        Assert.Equal("NCC Đề Xuất C", newLine.ProposalSupplierName);
        Assert.Equal("Giao nhanh", newLine.ProposalNote);
        Assert.Equal("approved", newLine.ProposalStatus);

        Assert.Equal(2m, newLine.PurchaseKgPerUnit);
        Assert.Equal(47500m, newLine.PurchaseUnitPrice);
        Assert.Equal(5m * 2m * 47500m, newLine.PurchaseAmount);
        Assert.Equal("NCC Mua C", newLine.PurchaseSupplierName);
        Assert.Equal("Chốt đơn", newLine.PurchaseNote);

        Assert.Equal(47000m, newLine.SelectedUnitPrice);
        Assert.Equal(2m, newLine.SelectedKgPerUnit);
        Assert.Equal(5m * 2m * 47000m, newLine.SelectedAmount);
        Assert.Equal("NCC Chọn C", newLine.SelectedSupplierName);
        Assert.Equal("Đạt chuẩn CO/CQ", newLine.SelectionReason);

        // Totals: ProposalTotal = (10*98000) + (5*2*48000) = 980000 + 480000 = 1460000
        // PurchaseTotal = (10*97000) + (5*2*47000) = 970000 + 470000 = 1440000
        Assert.Equal(1460000m, reloaded.ProposalTotal);
        Assert.Equal(1440000m, reloaded.PurchaseTotal);
    }

    [Fact]
    public async Task ApproveRevisionL2_PreservesLivePurchaseStage_WhenOrderedQtyGreaterThanZero()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest(
                "MAT-A", "Thép H200", "cây", 10m,
                BudgetUnitPrice: 100000m, BudgetAmount: 1000000m,
                SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);
        var lineA = plan.Lines[0];

        // Place PO for 4 qty at 95000 -> sets OrderedQty = 4 and live Purchase* on lineA.
        await CreateApproveAndPlacePoAsync(plan.Code, lineA.Id, 4m, 95000m);

        var liveBefore = await _db.PurchasePlanLines.AsNoTracking().SingleAsync(l => l.Id == lineA.Id);
        Assert.Equal(4m, liveBefore.OrderedQty);

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Tăng SL khi đã đặt PO")))!;
        await _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
            Reason: "Tăng SL từ 10 lên 12, thử gửi Purchase* khác",
            Note: null,
            Lines:
            [
                new UpdatePurchasePlanRevisionLineRequest(
                    PlanLineId: lineA.Id,
                    MaterialCode: "MAT-A",
                    ProductName: "Thép H200",
                    Unit: "cây",
                    Quantity: 12m,
                    BudgetUnitPrice: 100000m,
                    ProposalUnitPrice: 99000m,
                    ProposalSupplierName: "NCC Đề Xuất Mới",
                    PurchaseKgPerUnit: 99m,
                    PurchaseUnitPrice: 123456m,
                    PurchaseSupplierName: "NCC Giả Mạo",
                    PurchaseNote: "Ghi đè sai",
                    SelectedUnitPrice: 96000m,
                    SelectedSupplierName: "NCC Thép Miền Nam",
                    SelectionReason: "Cập nhật chọn NCC"),
            ]));

        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(plan.Code, rev.Id);
        await _planService.ApproveRevisionL2Async(plan.Code, rev.Id);

        var liveAfter = await _db.PurchasePlanLines.AsNoTracking().SingleAsync(l => l.Id == lineA.Id);
        Assert.Equal(12m, liveAfter.Quantity);
        // Proposal* and Selected* updated:
        Assert.Equal(99000m, liveAfter.ProposalUnitPrice);
        Assert.Equal("NCC Đề Xuất Mới", liveAfter.ProposalSupplierName);
        Assert.Equal(96000m, liveAfter.SelectedUnitPrice);
        Assert.Equal("Cập nhật chọn NCC", liveAfter.SelectionReason);
        // Live Purchase* preserved intact (not overwritten by 123456 / "NCC Giả Mạo"):
        Assert.Equal(liveBefore.PurchaseKgPerUnit, liveAfter.PurchaseKgPerUnit);
        Assert.Equal(liveBefore.PurchaseUnitPrice, liveAfter.PurchaseUnitPrice);
        Assert.Equal(liveBefore.PurchaseAmount, liveAfter.PurchaseAmount);
        Assert.Equal(liveBefore.PurchaseSupplierName, liveAfter.PurchaseSupplierName);
        Assert.Equal(liveBefore.PurchaseNote, liveAfter.PurchaseNote);
    }

    [Fact]
    public async Task UpdateRevision_PreservesLumpSumStageAmounts_WhenStageUnitPricesAreNull()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest(
                MaterialCode: null,
                ProductName: "Chi phí vận chuyển cẩu hàng",
                Unit: "Gói",
                Quantity: 1m,
                LineType: PurchasePlanLineTypes.Expense,
                BudgetAmount: 5_000_000m),
        ]);
        var line = plan.Lines[0];

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Bổ sung thành tiền trọn gói")))!;
        var updated = (await _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
            Reason: "Cập nhật thành tiền giai đoạn không nhập đơn giá",
            Note: null,
            Lines:
            [
                new UpdatePurchasePlanRevisionLineRequest(
                    PlanLineId: line.Id,
                    LineType: PurchasePlanLineTypes.Expense,
                    ProductName: "Chi phí vận chuyển cẩu hàng",
                    Unit: "Gói",
                    Quantity: 1m,
                    BudgetAmount: 5_000_000m,
                    ProposalAmount: 4_800_000.126m,
                    ProposalSupplierName: "Vận tải Phương Nam",
                    SelectedAmount: 4_600_000m,
                    SelectedSupplierName: "Vận tải Phương Nam",
                    PurchaseAmount: 4_550_000m,
                    PurchaseSupplierName: "Vận tải Phương Nam"),
                new UpdatePurchasePlanRevisionLineRequest(
                    PlanLineId: null,
                    LineType: PurchasePlanLineTypes.Service,
                    ProductName: "Dịch vụ kiểm định mối hàn",
                    Unit: "Hệ",
                    Quantity: 1m,
                    BudgetAmount: 3_000_000m,
                    ProposalAmount: -100m,
                    SelectedAmount: 2_900_000m,
                    PurchaseAmount: 0m),
            ])))!;

        var existingLine = Assert.Single(updated.Lines, l => l.PlanLineId == line.Id);
        Assert.Equal(4_800_000.13m, existingLine.ProposalAmount);
        Assert.Equal(4_600_000m, existingLine.SelectedAmount);
        Assert.Equal(4_550_000m, existingLine.PurchaseAmount);

        var addedLine = Assert.Single(updated.Lines, l => l.PlanLineId is null);
        Assert.Null(addedLine.ProposalAmount);
        Assert.Equal(2_900_000m, addedLine.SelectedAmount);
        Assert.Equal(0m, addedLine.PurchaseAmount);

        var diff = Assert.Single(updated.DiffLines, d => d.PlanLineId == line.Id);
        Assert.Equal(PurchasePlanRevisionChangeTypes.Modified, diff.ChangeType);
    }

    [Fact]
    public async Task ComputePlanRevisionDiff_MarksModified_WhenOnlyStagePriceOrSupplierChanges()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest(
                "MAT-A", "Thép H200", "cây", 10m,
                BudgetUnitPrice: 100000m, BudgetAmount: 1000000m,
                ProposalUnitPrice: 98000m, ProposalAmount: 980000m, ProposalSupplierName: "NCC Đề Xuất",
                SelectedUnitPrice: 97000m, SelectedAmount: 970000m, SelectedSupplierName: "NCC Thép Miền Nam",
                PurchaseUnitPrice: 96000m, PurchaseAmount: 960000m, PurchaseSupplierName: "NCC Mua"),
        ]);
        var lineA = plan.Lines[0];

        // 1) No changes at all -> Unchanged
        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Kiểm tra diff")))!;
        var unchanged = (await _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
            Reason: "Giữ nguyên toàn bộ",
            Note: null,
            Lines:
            [
                new UpdatePurchasePlanRevisionLineRequest(
                    PlanLineId: lineA.Id,
                    MaterialCode: "MAT-A",
                    ProductName: "Thép H200",
                    Unit: "cây",
                    Quantity: 10m,
                    BudgetUnitPrice: 100000m,
                    BudgetAmount: 1000000m,
                    ProposalUnitPrice: 98000m,
                    ProposalSupplierName: "NCC Đề Xuất",
                    SelectedUnitPrice: 97000m,
                    SelectedSupplierName: "NCC Thép Miền Nam",
                    PurchaseUnitPrice: 96000m,
                    PurchaseSupplierName: "NCC Mua"),
            ])))!;
        Assert.Equal(PurchasePlanRevisionChangeTypes.Unchanged, Assert.Single(unchanged.DiffLines).ChangeType);

        // 2) Only stage price/supplier changes -> Modified
        var stageCases = new[]
        {
            new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m,
                ProposalUnitPrice: 99000m, ProposalSupplierName: "NCC Đề Xuất", SelectedUnitPrice: 97000m, SelectedSupplierName: "NCC Thép Miền Nam", PurchaseUnitPrice: 96000m, PurchaseSupplierName: "NCC Mua"),
            new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m,
                ProposalUnitPrice: 98000m, ProposalSupplierName: "NCC Đề Xuất Mới", SelectedUnitPrice: 97000m, SelectedSupplierName: "NCC Thép Miền Nam", PurchaseUnitPrice: 96000m, PurchaseSupplierName: "NCC Mua"),
            new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m,
                ProposalUnitPrice: 98000m, ProposalSupplierName: "NCC Đề Xuất", SelectedUnitPrice: 95500m, SelectedSupplierName: "NCC Thép Miền Nam", PurchaseUnitPrice: 96000m, PurchaseSupplierName: "NCC Mua"),
            new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m,
                ProposalUnitPrice: 98000m, ProposalSupplierName: "NCC Đề Xuất", SelectedUnitPrice: 97000m, SelectedSupplierName: "NCC Chọn Mới", PurchaseUnitPrice: 96000m, PurchaseSupplierName: "NCC Mua"),
            new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m,
                ProposalUnitPrice: 98000m, ProposalSupplierName: "NCC Đề Xuất", SelectedUnitPrice: 97000m, SelectedSupplierName: "NCC Thép Miền Nam", PurchaseUnitPrice: 94000m, PurchaseSupplierName: "NCC Mua"),
            new UpdatePurchasePlanRevisionLineRequest(lineA.Id, MaterialCode: "MAT-A", ProductName: "Thép H200", Unit: "cây", Quantity: 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m,
                ProposalUnitPrice: 98000m, ProposalSupplierName: "NCC Đề Xuất", SelectedUnitPrice: 97000m, SelectedSupplierName: "NCC Thép Miền Nam", PurchaseUnitPrice: 96000m, PurchaseSupplierName: "NCC Mua Mới"),
        };

        foreach (var stageLine in stageCases)
        {
            var modified = (await _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
                Reason: "Chỉ sửa giai đoạn",
                Note: null,
                Lines: [stageLine])))!;
            Assert.Equal(PurchasePlanRevisionChangeTypes.Modified, Assert.Single(modified.DiffLines).ChangeType);
        }
    }

    [Fact]
    public async Task Revision_TracksMaterialGroupInDiff_AndResolvesLevel1CategoryLevel2MaterialGroupOnApprove()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest(
                "MAT-A", "Thép H200", "cây", 10m,
                BudgetUnitPrice: 100000m,
                BudgetAmount: 1000000m,
                MaterialGroup: "Nhóm ban đầu"),
        ]);
        var lineA = plan.Lines[0];
        Assert.Equal("Thép kết cấu", lineA.Category);
        Assert.Equal("Nhóm ban đầu", lineA.MaterialGroup);

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Cập nhật nhóm vật tư")))!;

        // 1) Unchanged MaterialGroup -> Unchanged
        var unchanged = (await _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
            Reason: "Giữ nguyên nhóm",
            Note: null,
            Lines:
            [
                new UpdatePurchasePlanRevisionLineRequest(
                    PlanLineId: lineA.Id,
                    MaterialCode: "MAT-A",
                    ProductName: "Thép H200",
                    Unit: "cây",
                    Quantity: 10m,
                    Category: "Thép kết cấu",
                    BudgetUnitPrice: 100000m,
                    BudgetAmount: 1000000m,
                    MaterialGroup: "Nhóm ban đầu"),
            ])))!;
        var unchangedDiff = Assert.Single(unchanged.DiffLines);
        Assert.Equal(PurchasePlanRevisionChangeTypes.Unchanged, unchangedDiff.ChangeType);
        Assert.Equal("Nhóm ban đầu", unchangedDiff.BeforeMaterialGroup);
        Assert.Equal("Nhóm ban đầu", unchangedDiff.AfterMaterialGroup);

        // 2) Only MaterialGroup changed + new Level-2 material added -> Modified + Added with Before/AfterMaterialGroup
        var updated = (await _planService.UpdateRevisionAsync(plan.Code, rev.Id, new UpdatePurchasePlanRevisionRequest(
            Reason: "Đổi nhóm vật tư & thêm MAT-C",
            Note: null,
            Lines:
            [
                new UpdatePurchasePlanRevisionLineRequest(
                    PlanLineId: lineA.Id,
                    MaterialCode: "MAT-A",
                    ProductName: "Thép H200",
                    Unit: "cây",
                    Quantity: 10m,
                    Category: "Thép kết cấu",
                    BudgetUnitPrice: 100000m,
                    MaterialGroup: "Nhóm đã sửa"),
                new UpdatePurchasePlanRevisionLineRequest(
                    PlanLineId: null,
                    MaterialCode: "MAT-C",
                    ProductName: "Bản mã thép 10mm",
                    Unit: "tấm",
                    Quantity: 4m,
                    BudgetUnitPrice: 80000m),
            ])))!;

        var modDiff = Assert.Single(updated.DiffLines, d => d.PlanLineId == lineA.Id);
        Assert.Equal(PurchasePlanRevisionChangeTypes.Modified, modDiff.ChangeType);
        Assert.Equal("Nhóm ban đầu", modDiff.BeforeMaterialGroup);
        Assert.Equal("Nhóm đã sửa", modDiff.AfterMaterialGroup);

        var addDiff = Assert.Single(updated.DiffLines, d => d.PlanLineId is null);
        Assert.Equal(PurchasePlanRevisionChangeTypes.Added, addDiff.ChangeType);
        Assert.Null(addDiff.BeforeMaterialGroup);
        Assert.Equal("Thép hình", addDiff.AfterMaterialGroup);

        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(plan.Code, rev.Id);
        await _planService.ApproveRevisionL2Async(plan.Code, rev.Id);

        var reloaded = (await _planService.GetByCodeAsync(plan.Code))!;
        var reloadedA = reloaded.Lines.Single(l => l.Id == lineA.Id);
        Assert.Equal("Thép kết cấu", reloadedA.Category);
        Assert.Equal("Nhóm đã sửa", reloadedA.MaterialGroup);

        var reloadedC = reloaded.Lines.Single(l => l.MaterialCode == "MAT-C");
        Assert.Equal("Thép kết cấu", reloadedC.Category);
        Assert.Equal("Thép hình", reloadedC.MaterialGroup);
    }

    [Fact]
    public async Task ApproveRevisionL2_DeletingLineReferencedBySoftDeletedPo_SeversLinkAndSucceeds()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m, SelectedSupplierName: "NCC Thép Miền Nam"),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m, SelectedSupplierName: "NCC Thép Miền Nam"),
        ]);

        var lineA = plan.Lines.First(l => l.MaterialCode == "MAT-A");
        var lineB = plan.Lines.First(l => l.MaterialCode == "MAT-B");

        var po = await CreateDraftPoAsync(plan.Code, (lineB.Id, 2m, 50000m));
        var trackedPo = await _db.PurchaseOrders.FirstAsync(o => o.Code == po.Code);
        trackedPo.ApprovalStatus = PurchaseOrderApprovalStatuses.Approved;
        trackedPo.DeletedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Bỏ dòng có PO đã xóa mềm")))!;
        await _planService.UpdateRevisionAsync(
            plan.Code,
            rev.Id,
            new UpdatePurchasePlanRevisionRequest(
                Reason: "Chỉ giữ lại MAT-A",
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
        var approved = await _planService.ApproveRevisionL2Async(plan.Code, rev.Id);

        Assert.NotNull(approved);
        Assert.Equal(PurchasePlanRevisionStatuses.Approved, approved!.Status);

        var poItem = await _db.PurchaseOrderItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.PoCode == po.Code);
        Assert.Null(poItem.PlanLineId);

        var reloaded = (await _planService.GetByCodeAsync(plan.Code))!;
        Assert.Single(reloaded.Lines);
        Assert.Equal(lineA.Id, reloaded.Lines[0].Id);
    }

    [Fact]
    public async Task ApproveRevisionL2_ReorderingAndDeletingLines_UpdatesLineNumbersCleanlyAndSyncsMaterialCeiling()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m),
            new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m, BudgetAmount: 250000m),
            new CreatePurchasePlanLineRequest("MAT-C", "Bản mã thép 10mm", "tấm", 4m, BudgetUnitPrice: 80000m, BudgetAmount: 320000m),
        ]);

        var lineB = plan.Lines.First(l => l.MaterialCode == "MAT-B");
        var lineC = plan.Lines.First(l => l.MaterialCode == "MAT-C");

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest("Xóa dòng 1 và đảo thứ tự")))!;
        await _planService.UpdateRevisionAsync(
            plan.Code,
            rev.Id,
            new UpdatePurchasePlanRevisionRequest(
                Reason: "Xóa MAT-A, đảo MAT-C lên Line 1",
                Note: null,
                Lines:
                [
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: lineC.Id,
                        MaterialCode: "MAT-C",
                        ProductName: "Bản mã thép 10mm",
                        Unit: "tấm",
                        Quantity: 4m,
                        BudgetUnitPrice: 125000.456m),
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: lineB.Id,
                        MaterialCode: "MAT-B",
                        ProductName: "Bulong neo M20",
                        Unit: "bộ",
                        Quantity: 5m,
                        BudgetUnitPrice: 60000m),
                ]));

        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(plan.Code, rev.Id);
        await _planService.ApproveRevisionL2Async(plan.Code, rev.Id);

        var dbLines = await _db.PurchasePlanLines.AsNoTracking()
            .Where(l => l.PlanCode == plan.Code)
            .OrderBy(l => l.LineNo)
            .ToListAsync();
        Assert.Equal(2, dbLines.Count);
        Assert.Equal(1, dbLines[0].LineNo);
        Assert.Equal(lineC.Id, dbLines[0].Id);
        Assert.Equal(2, dbLines[1].LineNo);
        Assert.Equal(lineB.Id, dbLines[1].Id);

        var matC = await _db.Materials.AsNoTracking().SingleAsync(m => m.MaterialCode == "MAT-C");
        Assert.Equal(125000.46m, matC.CeilingPrice);
    }

    [Fact]
    public async Task ApproveRevisionL2_WithLinkedEstimateAndLongProductName_TruncatesSafelyWithoutCrash()
    {
        var plan = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
        [
            new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m, BudgetAmount: 1000000m),
        ]);
        var lineA = plan.Lines[0];

        var estId = Guid.NewGuid();
        var v1Id = Guid.NewGuid();
        var softDeletedV2Id = Guid.NewGuid();
        _db.PurchaseEstimates.Add(new PurchaseEstimate
        {
            Id = estId,
            Code = "DT-IP-01",
            ProjectCode = "DA-IP-01",
            Title = "Dự toán test",
            CurrentVersion = 1,
            Status = PurchaseEstimateStatuses.Approved,
            ConvertedPlanCode = plan.Code,
            CreatedByName = "User",
            UpdatedByName = "User",
        });
        _db.PurchaseEstimateVersions.AddRange(
            new PurchaseEstimateVersion
            {
                Id = v1Id,
                EstimateId = estId,
                VersionNumber = 1,
                UpdatedByName = "User",
                Lines =
                [
                    new PurchaseEstimateLine
                    {
                        VersionId = v1Id,
                        MaterialCode = "MAT-A",
                        MaterialName = "Thép H200",
                        Unit = "cây",
                        OldQty = 0m,
                        NewQty = 10m,
                        EstimateUnitPrice = 100000m,
                    },
                ],
            },
            new PurchaseEstimateVersion
            {
                Id = softDeletedV2Id,
                EstimateId = estId,
                VersionNumber = 2,
                UpdatedByName = "User",
                DeletedAt = DateTime.UtcNow,
            });
        await _db.SaveChangesAsync();

        var longName = new string('A', 600);
        var longNote = new string('N', 2500);
        var longSpec = new string('S', 1200);
        var longReason = new string('R', 2500);
        var longSelectionReason = new string('K', 1200);

        var rev = (await _planService.CreateRevisionAsync(plan.Code, new CreatePurchasePlanRevisionRequest(longReason)))!;
        await _planService.UpdateRevisionAsync(
            plan.Code,
            rev.Id,
            new UpdatePurchasePlanRevisionRequest(
                Reason: longReason,
                Note: longNote,
                Lines:
                [
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: lineA.Id,
                        MaterialCode: "MAT-A",
                        ProductName: longName,
                        Spec: longSpec,
                        Unit: "cây",
                        Quantity: 12m,
                        BudgetUnitPrice: 110000.555m,
                        LineNote: longNote,
                        SelectionReason: longSelectionReason),
                ]));

        await _planService.SubmitRevisionAsync(plan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(plan.Code, rev.Id);
        var approved = await _planService.ApproveRevisionL2Async(plan.Code, rev.Id);

        Assert.NotNull(approved);
        var dbLine = await _db.PurchasePlanLines.AsNoTracking().SingleAsync(l => l.Id == lineA.Id);
        Assert.Equal(500, dbLine.ProductName.Length);
        Assert.Equal(1000, dbLine.Spec!.Length);
        Assert.Equal(2000, dbLine.LineNote!.Length);
        Assert.Equal(1000, dbLine.SelectionReason!.Length);

        var reloadedPlan = await _db.PurchasePlans.AsNoTracking().SingleAsync(p => p.Code == plan.Code);
        Assert.Equal(2000, reloadedPlan.Note!.Length);

        var reloadedEst = await _db.PurchaseEstimates.AsNoTracking().SingleAsync(e => e.Id == estId);
        Assert.Equal(3, reloadedEst.CurrentVersion);

        var v3Line = await _db.PurchaseEstimateLines.AsNoTracking()
            .SingleAsync(l => l.Version!.EstimateId == estId && l.Version.VersionNumber == 3);
        Assert.True(v3Line.MaterialName.Length <= 255);
        Assert.Equal(110000.56m, v3Line.EstimateUnitPrice);
    }

    [Fact]
    public async Task ListAsync_IncludesApprovedPlansWithPendingInPlaceRevisions_InStatusFiltersAndGroupedView()
    {
        var planDraft = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
            [new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m)]);
        var revDraft = (await _planService.CreateRevisionAsync(planDraft.Code, new CreatePurchasePlanRevisionRequest("Nháp")))!;

        var planL1 = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
            [new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m)]);
        var revL1 = (await _planService.CreateRevisionAsync(planL1.Code, new CreatePurchasePlanRevisionRequest("Chờ L1")))!;
        await _planService.SubmitRevisionAsync(planL1.Code, revL1.Id);

        var adhocL2 = await CreateAndApprovePlanAsync(PurchasePlanKinds.Adhoc,
            [new CreatePurchasePlanLineRequest("MAT-B", "Bulong neo M20", "bộ", 5m, BudgetUnitPrice: 50000m)]);
        var revL2 = (await _planService.CreateRevisionAsync(adhocL2.Code, new CreatePurchasePlanRevisionRequest("Chờ L2")))!;
        await _planService.SubmitRevisionAsync(adhocL2.Code, revL2.Id);
        await _planService.ApproveRevisionL1Async(adhocL2.Code, revL2.Id);

        var planRejected = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
            [new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m)]);
        var revRejected = (await _planService.CreateRevisionAsync(planRejected.Code, new CreatePurchasePlanRevisionRequest("Từ chối")))!;
        await _planService.SubmitRevisionAsync(planRejected.Code, revRejected.Id);
        await _planService.RejectRevisionAsync(planRejected.Code, revRejected.Id, "Không hợp lệ");

        // Historical rejected v2 superseded by an approved v3: must NOT show in "rejected" filter.
        var planHistoricalRejected = await CreateAndApprovePlanAsync(PurchasePlanKinds.Plan,
            [new CreatePurchasePlanLineRequest("MAT-A", "Thép H200", "cây", 10m, BudgetUnitPrice: 100000m)]);
        var revHistRej = (await _planService.CreateRevisionAsync(planHistoricalRejected.Code, new CreatePurchasePlanRevisionRequest("Từ chối cũ")))!;
        await _planService.SubmitRevisionAsync(planHistoricalRejected.Code, revHistRej.Id);
        await _planService.RejectRevisionAsync(planHistoricalRejected.Code, revHistRej.Id, "Lần 1 chưa đạt");
        var revHistApproved = (await _planService.CreateRevisionAsync(planHistoricalRejected.Code, new CreatePurchasePlanRevisionRequest("Duyệt v3")))!;
        await _planService.SubmitRevisionAsync(planHistoricalRejected.Code, revHistApproved.Id);
        await _planService.ApproveRevisionL1Async(planHistoricalRejected.Code, revHistApproved.Id);
        await _planService.ApproveRevisionL2Async(planHistoricalRejected.Code, revHistApproved.Id);

        var draftRes = await _planService.ListAsync(1, 20, null, null, PurchasePlanStatuses.Draft, null, null, null);
        var draftDto = Assert.Single(draftRes.Items, i => i.Code == planDraft.Code);
        Assert.Equal(revDraft.Id, draftDto.PendingRevisionId);
        Assert.Equal(2, draftDto.PendingRevisionNumber);
        Assert.Equal(PurchasePlanRevisionStatuses.Draft, draftDto.PendingRevisionStatus);
        Assert.Equal(planDraft.Code, draftDto.PendingRevisionCode);
        Assert.Equal(2, draftDto.RevisionCount);

        var l1Res = await _planService.ListAsync(1, 20, null, null, PurchasePlanStatuses.PendingL1, null, null, null);
        var l1Dto = Assert.Single(l1Res.Items, i => i.Code == planL1.Code);
        Assert.Equal(revL1.Id, l1Dto.PendingRevisionId);
        Assert.Equal(PurchasePlanRevisionStatuses.PendingL1, l1Dto.PendingRevisionStatus);

        var l2AdhocRes = await _planService.ListAsync(1, 20, null, null, PurchasePlanStatuses.PendingL2, null, null, null, kind: PurchasePlanKinds.Adhoc);
        var l2Dto = Assert.Single(l2AdhocRes.Items, i => i.Code == adhocL2.Code);
        Assert.Equal(revL2.Id, l2Dto.PendingRevisionId);
        Assert.Equal(PurchasePlanRevisionStatuses.PendingL2, l2Dto.PendingRevisionStatus);

        var rejRes = await _planService.ListAsync(1, 20, null, null, PurchasePlanStatuses.Rejected, null, null, null);
        Assert.Contains(rejRes.Items, i => i.Code == planRejected.Code && i.PendingRevisionId == revRejected.Id);
        Assert.DoesNotContain(rejRes.Items, i => i.Code == planHistoricalRejected.Code);

        var groupedRes = await _planService.ListAsync(1, 20, null, null, null, null, null, null, groupByRoot: true);
        var groupedDraft = Assert.Single(groupedRes.Items, i => i.Code == planDraft.Code);
        Assert.Equal(revDraft.Id, groupedDraft.PendingRevisionId);
        Assert.Equal(2, groupedDraft.RevisionCount);

        var groupedHist = Assert.Single(groupedRes.Items, i => i.Code == planHistoricalRejected.Code);
        Assert.Null(groupedHist.PendingRevisionId);
        Assert.Null(groupedHist.PendingRevisionStatus);
        Assert.Equal(3, groupedHist.RevisionCount);
    }

    public void Dispose() => _db.Dispose();
}
