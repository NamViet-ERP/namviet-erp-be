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

public class PurchaseOrderRevisionsTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new();
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;

    public PurchaseOrderRevisionsTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"po-revisions-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        Seed();

        _plans = new PurchasePlanService(
            _db, new PurchasePlanCodeGenerator(_db), _user, new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(), new UpdatePurchasePlanRequestValidator());
        _orders = new PurchaseOrderService(
            _db, new PurchaseOrderCodeGenerator(_db), _plans, _user, new FakeActivityEventWriter(),
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(), new UpdatePurchaseOrderRequestValidator());
    }

    [Fact]
    public async Task CreateRevision_AutoCreatesV1Baseline_AndBlocksDuplicateActiveDraft()
    {
        var (plan, order) = await CreateApprovedPlacedOrderAsync(planQty: 20, orderedQty: 10, unitPrice: 1000m);

        var draft = await _orders.CreateRevisionAsync(order.Code, new CreatePurchaseOrderRevisionRequest("Điều chỉnh số lượng"));
        Assert.NotNull(draft);
        Assert.Equal(2, draft!.RevisionNumber);
        Assert.Equal(PurchaseOrderRevisionStatuses.Draft, draft.Status);
        Assert.Equal(10000m, draft.PreviousTotalAmount);

        var revisions = await _orders.ListRevisionsAsync(order.Code);
        Assert.NotNull(revisions);
        Assert.Equal(2, revisions!.Count);

        var v1 = revisions.Single(r => r.RevisionNumber == 1);
        Assert.Equal(PurchaseOrderRevisionStatuses.Approved, v1.Status);
        Assert.Equal(10000m, v1.TotalAmount);
        Assert.Single(v1.Lines);
        Assert.Equal(order.Lines[0].Id, v1.Lines[0].PoItemId);
        Assert.Equal(PurchaseOrderRevisionChangeTypes.Unchanged, v1.Lines[0].ChangeType);

        var dupEx = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orders.CreateRevisionAsync(order.Code, new CreatePurchaseOrderRevisionRequest("Tạo trùng")));
        Assert.Contains("chưa hoàn tất", dupEx.Message, StringComparison.OrdinalIgnoreCase);

        Assert.NotNull(plan);
    }

    [Fact]
    public async Task UpdateRevision_ValidatesInvariants_QtyBelowReceived_AndRemoveBlocked()
    {
        var (_, order) = await CreateApprovedPlacedOrderAsync(planQty: 20, orderedQty: 10, unitPrice: 1000m, includeSecondLine: true);
        var line1 = order.Lines[0];
        var line2 = order.Lines[1];

        // Mark line1 as partially received (4)
        var trackedLine1 = await _db.PurchaseOrderItems.FirstAsync(i => i.Id == line1.Id);
        trackedLine1.Received = 4m;
        await _db.SaveChangesAsync();

        var draft = await _orders.CreateRevisionAsync(order.Code, new CreatePurchaseOrderRevisionRequest("Test invariants"));
        Assert.NotNull(draft);

        // 1. Block qty < received
        var qtyEx = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orders.UpdateRevisionAsync(order.Code, draft!.Id, new UpdatePurchaseOrderRevisionRequest(
                "Giảm quá SL nhận",
                order.OrderDate,
                order.Note,
                [
                    new(line1.Id, line1.PlanLineId, 3m, 1000m, null, null),
                    new(line2.Id, line2.PlanLineId, 5m, 2000m, null, null),
                ])));
        Assert.Contains("đã nhận", qtyEx.Message, StringComparison.OrdinalIgnoreCase);

        // 2. Block removing line with received > 0
        var rmReceivedEx = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orders.UpdateRevisionAsync(order.Code, draft!.Id, new UpdatePurchaseOrderRevisionRequest(
                "Xóa dòng đã nhận",
                order.OrderDate,
                order.Note,
                [
                    new(line2.Id, line2.PlanLineId, 5m, 2000m, null, null),
                ])));
        Assert.Contains("giao nhận", rmReceivedEx.Message, StringComparison.OrdinalIgnoreCase);

        // 3. Block removing line with warranty
        _db.PurchaseWarranties.Add(new PurchaseWarranty
        {
            Code = "BH-0001",
            PoCode = order.Code,
            PoItemId = line2.Id,
            MaterialName = line2.Name,
            WarrantyMonths = 12,
            AnchorType = PurchaseWarrantyAnchorTypes.Delivery,
            Status = PurchaseWarrantyStatuses.PendingAnchor,
        });
        await _db.SaveChangesAsync();

        var rmWarrantyEx = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orders.UpdateRevisionAsync(order.Code, draft!.Id, new UpdatePurchaseOrderRevisionRequest(
                "Xóa dòng có bảo hành",
                order.OrderDate,
                order.Note,
                [
                    new(line1.Id, line1.PlanLineId, 10m, 1000m, null, null),
                ])));
        Assert.Contains("bảo hành", rmWarrantyEx.Message, StringComparison.OrdinalIgnoreCase);

        // 4. Remove warranty and add defect item -> still blocked
        var warranties = await _db.PurchaseWarranties.Where(w => w.PoItemId == line2.Id).ToListAsync();
        _db.PurchaseWarranties.RemoveRange(warranties);
        _db.PurchaseDefectItems.Add(new PurchaseDefectItem
        {
            TicketCode = "HL-TEST-01",
            PoItemId = line2.Id,
            MaterialCode = line2.MaterialCode,
            Name = line2.Name,
            Quantity = 1m,
            LineReason = "Móp méo",
        });
        await _db.SaveChangesAsync();

        var rmDefectEx = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orders.UpdateRevisionAsync(order.Code, draft!.Id, new UpdatePurchaseOrderRevisionRequest(
                "Xóa dòng có hàng lỗi",
                order.OrderDate,
                order.Note,
                [
                    new(line1.Id, line1.PlanLineId, 10m, 1000m, null, null),
                ])));
        Assert.Contains("hàng lỗi", rmDefectEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FullWorkflow_DraftSubmitApproveL1ApproveL2_PreservesPoCodeAndItemId_AndUpdatesPlanDelta()
    {
        var (plan, order) = await CreateApprovedPlacedOrderAsync(planQty: 20, orderedQty: 10, unitPrice: 1000m);
        var originalItemId = order.Lines[0].Id;
        var originalPlanLineId = order.Lines[0].PlanLineId!.Value;

        var draft = await _orders.CreateRevisionAsync(order.Code, new CreatePurchaseOrderRevisionRequest("Tăng SL lên 15 và đổi giá"));
        Assert.NotNull(draft);

        var updated = await _orders.UpdateRevisionAsync(order.Code, draft!.Id, new UpdatePurchaseOrderRevisionRequest(
            "Tăng SL lên 15 và đổi giá 1200",
            order.OrderDate.AddDays(2),
            "Ghi chú sửa đổi v2",
            [
                new(originalItemId, originalPlanLineId, 15m, 1200m, order.OrderDate.AddDays(10), "Giao gấp", WarrantyMonths: 6, WarrantyAnchorType: "delivery"),
            ]));
        Assert.NotNull(updated);
        Assert.Equal(18000m, updated!.TotalAmount);
        Assert.Equal(10000m, updated.PreviousTotalAmount);
        Assert.Equal(PurchaseOrderRevisionChangeTypes.Modified, updated.Lines.Single().ChangeType);
        Assert.Equal(10m, updated.Lines.Single().PrevOrdered);
        Assert.Equal(1000m, updated.Lines.Single().PrevPoPrice);

        var submitted = await _orders.SubmitRevisionAsync(order.Code, draft.Id);
        Assert.Equal(PurchaseOrderRevisionStatuses.PendingL1, submitted!.Status);

        var l1 = await _orders.ApproveRevisionL1Async(order.Code, draft.Id);
        Assert.Equal(PurchaseOrderRevisionStatuses.PendingL2, l1!.Status);

        var l2 = await _orders.ApproveRevisionL2Async(order.Code, draft.Id);
        Assert.Equal(PurchaseOrderRevisionStatuses.Approved, l2!.Status);

        // Verify PO updated in-place preserving PoCode and PoItemId
        var reloadedPo = await _orders.GetByCodeAsync(order.Code);
        Assert.NotNull(reloadedPo);
        Assert.Equal(order.Code, reloadedPo!.Code);
        Assert.Equal(2, reloadedPo.CurrentRevisionNumber);
        Assert.Equal(18000m, reloadedPo.TotalAmount);
        Assert.Equal("Ghi chú sửa đổi v2", reloadedPo.Note);
        Assert.Single(reloadedPo.Lines);
        Assert.Equal(originalItemId, reloadedPo.Lines[0].Id);
        Assert.Equal(15m, reloadedPo.Lines[0].Ordered);
        Assert.Equal(1200m, reloadedPo.Lines[0].PoPrice);
        Assert.Equal(6, reloadedPo.Lines[0].WarrantyMonths);

        // Verify v1 is superseded and v2 is approved
        var allRevs = await _orders.ListRevisionsAsync(order.Code);
        Assert.Equal(PurchaseOrderRevisionStatuses.Superseded, allRevs!.Single(r => r.RevisionNumber == 1).Status);
        Assert.Equal(PurchaseOrderRevisionStatuses.Approved, allRevs!.Single(r => r.RevisionNumber == 2).Status);

        // Verify KHMH OrderedQty adjusted by delta (+5)
        var planLine = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == originalPlanLineId);
        Assert.Equal(15m, planLine.OrderedQty);
        Assert.Equal(5m, planLine.RemainingOrderableQty);
        Assert.NotNull(plan);
    }

    [Fact]
    public async Task ApproveL2_BlocksWhenNewTotalBelowPaidAmount()
    {
        var (_, order) = await CreateApprovedPlacedOrderAsync(planQty: 20, orderedQty: 10, unitPrice: 1000m);
        var line = order.Lines[0];

        // Record a paid payment of 9000
        _db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "TT-TEST-01",
            PoCode = order.Code,
            StageNumber = 1,
            SupplierId = order.SupplierId,
            PreVatAmount = 9000m,
            Amount = 9000m,
            Status = PurchasePaymentStatuses.Paid,
        });
        await _db.SaveChangesAsync();

        var draft = await _orders.CreateRevisionAsync(order.Code, new CreatePurchaseOrderRevisionRequest("Giảm đơn giá"));
        await _orders.UpdateRevisionAsync(order.Code, draft!.Id, new UpdatePurchaseOrderRevisionRequest(
            "Giảm xuống 8000",
            order.OrderDate,
            order.Note,
            [new(line.Id, line.PlanLineId, 8m, 1000m, null, null)]));
        await _orders.SubmitRevisionAsync(order.Code, draft.Id);
        await _orders.ApproveRevisionL1Async(order.Code, draft.Id);

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orders.ApproveRevisionL2Async(order.Code, draft.Id));
        Assert.Contains("nhỏ hơn", ex.Message, StringComparison.OrdinalIgnoreCase);

        // PO remains untouched
        var poAfter = await _db.PurchaseOrders.AsNoTracking().FirstAsync(o => o.Code == order.Code);
        Assert.Equal(10000m, poAfter.TotalAmount);
        Assert.Equal(1, poAfter.CurrentRevisionNumber);
    }

    [Fact]
    public async Task RejectAndDeleteRevision_WorkCleanly()
    {
        var (_, order) = await CreateApprovedPlacedOrderAsync(planQty: 20, orderedQty: 10, unitPrice: 1000m);

        var draft = await _orders.CreateRevisionAsync(order.Code, new CreatePurchaseOrderRevisionRequest("Cần chỉnh giá"));
        await _orders.SubmitRevisionAsync(order.Code, draft!.Id);

        var rejected = await _orders.RejectRevisionAsync(order.Code, draft.Id, "Chưa thống nhất với NCC");
        Assert.NotNull(rejected);
        Assert.Equal(PurchaseOrderRevisionStatuses.Rejected, rejected!.Status);
        Assert.Equal("Chưa thống nhất với NCC", rejected.RejectReason);

        var deleted = await _orders.DeleteRevisionAsync(order.Code, draft.Id);
        Assert.True(deleted);

        var revs = await _orders.ListRevisionsAsync(order.Code);
        Assert.Single(revs!); // only baseline v1 remains
        Assert.Equal(1, revs[0].RevisionNumber);

        // Cannot delete approved baseline v1
        var delV1Ex = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orders.DeleteRevisionAsync(order.Code, revs[0].Id));
        Assert.Contains("nháp hoặc bị từ chối", delV1Ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListAsync_IncludesApprovedOrdersWithPendingRevisions_AndPopulatesRevisionMetadata()
    {
        var (_, orderL1) = await CreateApprovedPlacedOrderAsync(planQty: 20, orderedQty: 5, unitPrice: 1000m);
        var revL1 = (await _orders.CreateRevisionAsync(orderL1.Code, new CreatePurchaseOrderRevisionRequest("Chờ L1")))!;
        await _orders.SubmitRevisionAsync(orderL1.Code, revL1.Id);

        var (_, orderL2) = await CreateApprovedPlacedOrderAsync(planQty: 20, orderedQty: 5, unitPrice: 1000m);
        var revL2 = (await _orders.CreateRevisionAsync(orderL2.Code, new CreatePurchaseOrderRevisionRequest("Chờ L2")))!;
        await _orders.SubmitRevisionAsync(orderL2.Code, revL2.Id);
        await _orders.ApproveRevisionL1Async(orderL2.Code, revL2.Id);

        var (_, orderHist) = await CreateApprovedPlacedOrderAsync(planQty: 20, orderedQty: 5, unitPrice: 1000m);
        var revHistRej = (await _orders.CreateRevisionAsync(orderHist.Code, new CreatePurchaseOrderRevisionRequest("Từ chối cũ")))!;
        await _orders.SubmitRevisionAsync(orderHist.Code, revHistRej.Id);
        await _orders.RejectRevisionAsync(orderHist.Code, revHistRej.Id, "Từ chối");
        var revHistApp = (await _orders.CreateRevisionAsync(orderHist.Code, new CreatePurchaseOrderRevisionRequest("Duyệt v3")))!;
        await _orders.SubmitRevisionAsync(orderHist.Code, revHistApp.Id);
        await _orders.ApproveRevisionL1Async(orderHist.Code, revHistApp.Id);
        await _orders.ApproveRevisionL2Async(orderHist.Code, revHistApp.Id);

        var l1Page = await _orders.ListAsync(
            1, 20, null, null, null, null, null, null, null, null,
            approvalStatus: PurchaseOrderApprovalStatuses.PendingL1);
        var l1Dto = Assert.Single(l1Page.Items, o => o.Code == orderL1.Code);
        Assert.Equal(2, l1Dto.RevisionCount);
        Assert.Equal(revL1.Id, l1Dto.PendingRevisionId);
        Assert.Equal(2, l1Dto.PendingRevisionNumber);
        Assert.Equal(PurchaseOrderRevisionStatuses.PendingL1, l1Dto.PendingRevisionStatus);

        var l2Page = await _orders.ListAsync(
            1, 20, null, null, null, null, null, null, null, null,
            approvalStatus: PurchaseOrderApprovalStatuses.PendingL2);
        var l2Dto = Assert.Single(l2Page.Items, o => o.Code == orderL2.Code);
        Assert.Equal(revL2.Id, l2Dto.PendingRevisionId);
        Assert.Equal(PurchaseOrderRevisionStatuses.PendingL2, l2Dto.PendingRevisionStatus);

        var rejPage = await _orders.ListAsync(
            1, 20, null, null, null, null, null, null, null, null,
            approvalStatus: PurchaseOrderApprovalStatuses.Rejected);
        Assert.DoesNotContain(rejPage.Items, o => o.Code == orderHist.Code);
    }

    private async Task<(PurchasePlanDetailDto Plan, PurchaseOrderDetailDto Order)> CreateApprovedPlacedOrderAsync(
        decimal planQty,
        decimal orderedQty,
        decimal unitPrice,
        bool includeSecondLine = false)
    {
        var created = await _plans.CreateAsync(new CreatePurchasePlanRequest("DA-TEST", "test"), CancellationToken.None);
        var plan = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == created.Code);

        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 1,
            MaterialCode = "VT-ONG",
            ProductName = "Ống thép",
            Unit = "Cái",
            Quantity = planQty,
            ProposalSupplierName = "NCC Alpha",
            SelectedSupplierName = "NCC Alpha",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = unitPrice,
            BudgetAmount = unitPrice * planQty,
        });

        if (includeSecondLine)
        {
            plan.Lines.Add(new PurchasePlanLine
            {
                PlanCode = plan.Code,
                LineNo = 2,
                MaterialCode = "VT-VAN",
                ProductName = "Van bi inox",
                Unit = "Cái",
                Quantity = planQty,
                ProposalSupplierName = "NCC Alpha",
                SelectedSupplierName = "NCC Alpha",
                PurchaseStatus = PurchaseLineStatuses.NotPurchased,
                BudgetUnitPrice = 2000m,
                BudgetAmount = 2000m * planQty,
            });
        }

        _plans.RecalcTotals(plan);
        await _db.SaveChangesAsync();
        await _plans.SubmitAsync(plan.Code, CancellationToken.None);
        await _plans.ApproveL1Async(plan.Code, CancellationToken.None);
        await _plans.ApproveL2Async(plan.Code, CancellationToken.None);

        var planDto = (await _plans.GetByCodeAsync(plan.Code))!;
        var reqLines = new List<CreatePurchaseOrderLineRequest>
        {
            new(planDto.Lines[0].Id, orderedQty, unitPrice, null, null),
        };
        if (includeSecondLine)
            reqLines.Add(new(planDto.Lines[1].Id, 5m, 2000m, null, null));

        var order = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            planDto.Code, 1, null, "Đơn gốc", reqLines, Installments: [new(1, 100, ["OTHER"])]));
        await _orders.ApproveAsync(order.Code);
        var placed = await _orders.PlaceAsync(order.Code);
        return (planDto, placed!);
    }

    private void Seed()
    {
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-TEST",
            ProjectName = "Dự án test",
            PmName = "PM",
            StartDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = ProjectStatus.Active,
        });
        _db.Suppliers.Add(new Supplier
        {
            Id = 1,
            SupplierCode = "NCC-A",
            SupplierName = "NCC Alpha",
            MaxDebtDays = 30,
            ApprovalStatus = SupplierApprovalStatuses.Approved,
        });
        _db.Materials.AddRange(
            new Material
            {
                MaterialCode = "VT-ONG",
                MaterialName = "Ống thép",
                CategoryId = 1,
                Unit = "Cái",
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "VT-VAN",
                MaterialName = "Van bi inox",
                CategoryId = 1,
                Unit = "Cái",
                IsActive = true,
            });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }
}
