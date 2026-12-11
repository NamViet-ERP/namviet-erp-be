using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class PurchaseOrderTwoLevelApprovalAndPriceComparisonTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly MutableUser _user = new();
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;

    public PurchaseOrderTwoLevelApprovalAndPriceComparisonTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"po-2level-{Guid.NewGuid():N}")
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
    public async Task TwoLevelApproval_FullFlow_Draft_PendingL1_PendingL2_Approved_Placed()
    {
        var plan = await SeedPlanAsync(qty: 10m, budgetPrice: 120_000m, proposalPrice: 105_000m, selectedPrice: 100_000m);

        _user.Set("NV Cung Ứng", "nv@namviet.vn");
        var draft = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, "PO mới",
            [new(plan.Lines[0].Id, 5m, 95_000m, null, null)],
            Installments: OneInstallment()));
        Assert.Equal(PurchaseOrderApprovalStatuses.Draft, draft.ApprovalStatus);

        // Cannot approve L1/L2 or place directly from draft
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.ApproveL1Async(draft.Code));
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.ApproveL2Async(draft.Code));
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.PlaceAsync(draft.Code));

        // Submit -> pending_l1
        var pendingL1 = await _orders.SubmitAsync(draft.Code);
        Assert.NotNull(pendingL1);
        Assert.Equal(PurchaseOrderApprovalStatuses.PendingL1, pendingL1.ApprovalStatus);
        Assert.Equal("NV Cung Ứng", pendingL1.SubmittedByName);
        Assert.NotNull(pendingL1.SubmittedAt);

        // Locked from update & L2 while pending_l1
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.UpdateAsync(
            draft.Code, new UpdatePurchaseOrderRequest(null, null, [new(plan.Lines[0].Id, 5m, 90_000m, null, null)])));
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.ApproveL2Async(draft.Code));

        // L1 Approve -> pending_l2
        _user.Set("Nguyễn Thị Kiều Anh", "kieuanh@namviet.vn");
        var pendingL2 = await _orders.ApproveL1Async(draft.Code);
        Assert.NotNull(pendingL2);
        Assert.Equal(PurchaseOrderApprovalStatuses.PendingL2, pendingL2.ApprovalStatus);
        Assert.Equal("Nguyễn Thị Kiều Anh", pendingL2.L1ApprovedByName);
        Assert.NotNull(pendingL2.L1ApprovedAt);
        Assert.Null(pendingL2.ApprovedByName);

        // Locked from update & place while pending_l2
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.UpdateAsync(
            draft.Code, new UpdatePurchaseOrderRequest(null, null, [new(plan.Lines[0].Id, 5m, 90_000m, null, null)])));
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.PlaceAsync(draft.Code));

        // L2 Approve -> approved (syncs legacy Approved*)
        _user.Set("Ngộ Tranh", "sep@namviet.vn");
        var approved = await _orders.ApproveL2Async(draft.Code);
        Assert.NotNull(approved);
        Assert.Equal(PurchaseOrderApprovalStatuses.Approved, approved.ApprovalStatus);
        Assert.Equal("Nguyễn Thị Kiều Anh", approved.L1ApprovedByName);
        Assert.Equal("Ngộ Tranh", approved.L2ApprovedByName);
        Assert.NotNull(approved.L2ApprovedAt);
        Assert.Equal("Ngộ Tranh", approved.ApprovedByName);
        Assert.Equal(approved.L2ApprovedAt, approved.ApprovedAt);

        // Place succeeds after L2
        var placed = await _orders.PlaceAsync(draft.Code);
        Assert.Equal(PurchaseOrderPlacementStatuses.Placed, placed!.OrderPlacementStatus);
    }

    [Fact]
    public async Task Reject_FromL1OrL2_ReleasesPlanQuota_AllowsEditAndResubmit()
    {
        var plan = await SeedPlanAsync(qty: 10m, budgetPrice: 100_000m, proposalPrice: 100_000m, selectedPrice: 100_000m);

        var po1 = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new(plan.Lines[0].Id, 8m, 110_000m, null, null)],
            Installments: OneInstallment()));
        Assert.Equal(2m, (await _plans.GetByCodeAsync(plan.Code))!.Lines[0].RemainingOrderableQty);

        await _orders.SubmitAsync(po1.Code);

        // Reject at L1
        _user.Set("Kiều Anh", "ka@namviet.vn");
        var rejected = await _orders.RejectAsync(po1.Code, "Giá cao hơn kế hoạch 10%, đề nghị thương lượng lại");
        Assert.Equal(PurchaseOrderApprovalStatuses.Rejected, rejected!.ApprovalStatus);
        Assert.Equal("Kiều Anh", rejected.RejectedByName);
        Assert.NotNull(rejected.RejectedAt);
        Assert.Equal("Giá cao hơn kế hoạch 10%, đề nghị thương lượng lại", rejected.RejectReason);

        // Rejected PO does NOT reserve KHMH remaining orderable qty
        Assert.Equal(10m, (await _plans.GetByCodeAsync(plan.Code))!.Lines[0].RemainingOrderableQty);

        // Another PO can temporarily use 4m (remaining becomes 6m)
        var po2 = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new(plan.Lines[0].Id, 4m, 98_000m, null, null)],
            Installments: OneInstallment()));
        Assert.Equal(6m, (await _plans.GetByCodeAsync(plan.Code))!.Lines[0].RemainingOrderableQty);

        // Direct resubmit of po1 (8m > 6m remaining) is blocked
        await Assert.ThrowsAsync<PurchasingConflictException>(() => _orders.SubmitAsync(po1.Code));

        // Editing rejected po1 to 6m and lower price resets to draft & clears reject info
        var edited = await _orders.UpdateAsync(po1.Code, new UpdatePurchaseOrderRequest(
            "Đã thương lượng lại giá", null,
            [new(plan.Lines[0].Id, 6m, 95_000m, null, null)]));
        Assert.Equal(PurchaseOrderApprovalStatuses.Draft, edited!.ApprovalStatus);
        Assert.Null(edited.RejectedByName);
        Assert.Null(edited.RejectedAt);
        Assert.Null(edited.RejectReason);

        // Resubmit -> L1 -> Reject at L2
        await _orders.SubmitAsync(po1.Code);
        await _orders.ApproveL1Async(po1.Code);
        _user.Set("Sếp", "sep@namviet.vn");
        var rejectedL2 = await _orders.RejectAsync(po1.Code, "Chờ xác nhận tiến độ giao hàng");
        Assert.Equal(PurchaseOrderApprovalStatuses.Rejected, rejectedL2!.ApprovalStatus);
        Assert.Equal("Sếp", rejectedL2.RejectedByName);
        Assert.Equal("Chờ xác nhận tiến độ giao hàng", rejectedL2.RejectReason);
    }

    [Fact]
    public async Task Unapprove_FromPendingL1_PendingL2_OrApproved_ResetsAllApprovalMetadata()
    {
        var plan = await SeedPlanAsync(qty: 10m, budgetPrice: 100_000m, proposalPrice: 100_000m, selectedPrice: 100_000m);
        var po = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new(plan.Lines[0].Id, 3m, 95_000m, null, null)],
            Installments: OneInstallment()));

        await _orders.SubmitAsync(po.Code);
        var backFromL1 = await _orders.UnapproveAsync(po.Code);
        Assert.Equal(PurchaseOrderApprovalStatuses.Draft, backFromL1!.ApprovalStatus);
        Assert.Null(backFromL1.SubmittedByName);
        Assert.Null(backFromL1.SubmittedAt);

        await _orders.SubmitAsync(po.Code);
        await _orders.ApproveL1Async(po.Code);
        await _orders.ApproveL2Async(po.Code);
        var backFromApproved = await _orders.UnapproveAsync(po.Code);
        Assert.Equal(PurchaseOrderApprovalStatuses.Draft, backFromApproved!.ApprovalStatus);
        Assert.Null(backFromApproved.SubmittedByName);
        Assert.Null(backFromApproved.L1ApprovedByName);
        Assert.Null(backFromApproved.L2ApprovedByName);
        Assert.Null(backFromApproved.ApprovedByName);
    }

    [Fact]
    public async Task PriceComparison_ComputesPriorityAndVariance_InDetailAndList()
    {
        // Selected (100k) > Proposal (110k) > Budget (120k)
        var plan = await SeedPlanAsync(qty: 10m, budgetPrice: 120_000m, proposalPrice: 110_000m, selectedPrice: 100_000m);

        // PO 1: deal LOWER (90k vs 100k plan -> -10%)
        var poLower = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new(plan.Lines[0].Id, 4m, 90_000m, null, null)],
            Installments: OneInstallment()));

        Assert.Equal(400_000m, poLower.PlanTotalAmount);
        Assert.Equal(360_000m, poLower.TotalAmount);
        Assert.Equal(-40_000m, poLower.PriceVarianceAmount);
        Assert.Equal(-10m, poLower.PriceVariancePercent);

        var lineLower = poLower.Lines.Single();
        Assert.Equal(100_000m, lineLower.EstPrice);
        Assert.Equal(100_000m, lineLower.PlanUnitPrice);
        Assert.Equal(400_000m, lineLower.PlanLineAmount);
        Assert.Equal(120_000m, lineLower.BudgetUnitPrice);
        Assert.Equal(-40_000m, lineLower.PriceVarianceAmount);

        // PO 2: deal HIGHER (105k vs 100k plan -> +5%)
        var poHigher = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new(plan.Lines[0].Id, 2m, 105_000m, null, null)],
            Installments: OneInstallment()));

        Assert.Equal(200_000m, poHigher.PlanTotalAmount);
        Assert.Equal(210_000m, poHigher.TotalAmount);
        Assert.Equal(10_000m, poHigher.PriceVarianceAmount);
        Assert.Equal(5m, poHigher.PriceVariancePercent);

        // Submit PO1 so we can also verify ListAsync approvalStatus filter + price variance in list DTO
        await _orders.SubmitAsync(poLower.Code);
        var listPendingL1 = await _orders.ListAsync(
            1, 20, null, plan.Code, null, null, null, null, null, null,
            approvalStatus: PurchaseOrderApprovalStatuses.PendingL1);

        Assert.Single(listPendingL1.Items);
        var listItem = listPendingL1.Items[0];
        Assert.Equal(poLower.Code, listItem.Code);
        Assert.Equal(400_000m, listItem.PlanTotalAmount);
        Assert.Equal(-40_000m, listItem.PriceVarianceAmount);
        Assert.Equal(-10m, listItem.PriceVariancePercent);
        Assert.NotNull(listItem.SubmittedAt);
    }

    [Fact]
    public async Task MultiPoPlacement_ComputesWeightedAverageAndRollsBackOnCancelAndAdminUnapprove()
    {
        var plan = await SeedPlanAsync(qty: 10m, budgetPrice: 120_000m, proposalPrice: 105_000m, selectedPrice: 100_000m);

        // PO 1: qty 4 @ 90,000 = 360,000
        var po1 = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new(plan.Lines[0].Id, 4m, 90_000m, null, null)],
            Installments: OneInstallment()));
        await _orders.SubmitAsync(po1.Code);
        await _orders.ApproveL1Async(po1.Code);
        await _orders.ApproveL2Async(po1.Code);
        await _orders.PlaceAsync(po1.Code);

        // PO 2: qty 6 @ 80,000 = 480,000
        var po2 = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new(plan.Lines[0].Id, 6m, 80_000m, null, null)],
            Installments: OneInstallment()));
        await _orders.SubmitAsync(po2.Code);
        await _orders.ApproveL1Async(po2.Code);
        await _orders.ApproveL2Async(po2.Code);
        await _orders.PlaceAsync(po2.Code);

        // Total placed: 10 qty, amount = 840,000; PurchaseUnitPrice was backfilled once on PO1 (90,000) and not overwritten; Proposal & Selected untouched!
        var lineAfterBoth = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id);
        Assert.Equal(10m, lineAfterBoth.OrderedQty);
        Assert.Equal(840_000m, lineAfterBoth.PurchaseAmount);
        Assert.Equal(90_000m, lineAfterBoth.PurchaseUnitPrice);
        Assert.Equal(105_000m, lineAfterBoth.ProposalUnitPrice);
        Assert.Equal(100_000m, lineAfterBoth.SelectedUnitPrice);

        // Cancel PO 2 -> reverts PurchaseAmount to PO 1 only: qty 4, amount 360,000; PurchaseUnitPrice preserved
        await _orders.CancelAsync(po2.Code, "Hủy PO2");
        var lineAfterCancel = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id);
        Assert.Equal(4m, lineAfterCancel.OrderedQty);
        Assert.Equal(360_000m, lineAfterCancel.PurchaseAmount);
        Assert.Equal(90_000m, lineAfterCancel.PurchaseUnitPrice);

        // Admin unapproves placed PO 1 -> reverts to 0 qty, null PurchaseAmount; PurchaseUnitPrice preserved
        _user.Set("Admin", "admin@namviet.vn", ["Admin"]);
        await _orders.UnapproveAsync(po1.Code);
        var lineAfterUnapprove = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id);
        Assert.Equal(0m, lineAfterUnapprove.OrderedQty);
        Assert.Null(lineAfterUnapprove.PurchaseAmount);
        Assert.Equal(90_000m, lineAfterUnapprove.PurchaseUnitPrice);
        Assert.Equal(105_000m, lineAfterUnapprove.ProposalUnitPrice);
        Assert.Equal(100_000m, lineAfterUnapprove.SelectedUnitPrice);
    }

    [Fact]
    public async Task PriceComparison_PrioritizesPurchaseUnitPrice_AndPreservesBaselineAfterPlacement()
    {
        // KHMH Excel MUA HÀNG column (PurchaseUnitPrice) = 170,000 vs ProposalUnitPrice = 120,000
        var plan = await SeedPlanAsync(
            qty: 10m,
            budgetPrice: 115_000m,
            proposalPrice: 120_000m,
            selectedPrice: 125_000m,
            purchasePrice: 170_000m);

        // Case 1: PO at exact KHMH MUA HÀNG price (170,000) -> 0 variance (0%)
        var poExact = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, "PO đúng giá MUA HÀNG",
            [new(plan.Lines[0].Id, 4m, 170_000m, null, null)],
            Installments: OneInstallment()));

        Assert.Equal(680_000m, poExact.PlanTotalAmount);
        Assert.Equal(680_000m, poExact.TotalAmount);
        Assert.Equal(0m, poExact.PriceVarianceAmount);
        Assert.Equal(0m, poExact.PriceVariancePercent);
        Assert.Equal(170_000m, poExact.Lines.Single().EstPrice);
        Assert.Equal(170_000m, poExact.Lines.Single().PlanUnitPrice);

        // Case 2: Negotiated lower deal price (160,000) -> -10,000/unit (-50,000 total for qty 5)
        var poNegotiated = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, "PO thương lượng giảm giá",
            [new(plan.Lines[0].Id, 5m, 160_000m, null, null)],
            Installments: OneInstallment()));

        Assert.Equal(850_000m, poNegotiated.PlanTotalAmount);
        Assert.Equal(800_000m, poNegotiated.TotalAmount);
        Assert.Equal(-50_000m, poNegotiated.PriceVarianceAmount);
        Assert.Equal(-50_000m, poNegotiated.Lines.Single().PriceVarianceAmount);

        // Place PO -> baseline PurchaseUnitPrice MUST stay 170,000 so savings variance is preserved
        await _orders.SubmitAsync(poNegotiated.Code);
        await _orders.ApproveL1Async(poNegotiated.Code);
        await _orders.ApproveL2Async(poNegotiated.Code);
        var placed = await _orders.PlaceAsync(poNegotiated.Code);

        var lineAfterPlace = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id);
        Assert.Equal(170_000m, lineAfterPlace.PurchaseUnitPrice);
        Assert.Equal(800_000m, lineAfterPlace.PurchaseAmount);

        Assert.NotNull(placed);
        Assert.Equal(850_000m, placed.PlanTotalAmount);
        Assert.Equal(-50_000m, placed.PriceVarianceAmount);
        Assert.Equal(170_000m, placed.Lines.Single().PlanUnitPrice);

        // Cancel placed PO -> PurchaseUnitPrice baseline still remains 170,000
        await _orders.CancelAsync(poNegotiated.Code, "Hủy test");
        var lineAfterCancel = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id);
        Assert.Equal(170_000m, lineAfterCancel.PurchaseUnitPrice);
        Assert.Null(lineAfterCancel.PurchaseAmount);
    }

    [Fact]
    public async Task DualModeWeightFormula_SteelItem_InheritsPurchaseKgPerUnit_AndComputesAmount()
    {
        var plan = await SeedPlanAsync(
            qty: 1m,
            budgetPrice: null,
            proposalPrice: null,
            selectedPrice: null,
            purchasePrice: 26_313m,
            purchaseKgPerUnit: 2_434m);

        // 1) Matched price -> TotalAmount = 1 * 2434 * 26313 = 64,045,842.00, Variance = 0
        var poMatched = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new(plan.Lines[0].Id, 1m, 26_313m, null, null)],
            Installments: OneInstallment()));

        Assert.Equal(64_045_842.00m, poMatched.TotalAmount);
        Assert.Equal(64_045_842.00m, poMatched.PlanTotalAmount);
        Assert.Equal(0m, poMatched.PriceVarianceAmount);
        var matchedLine = Assert.Single(poMatched.Lines);
        Assert.Equal(2_434m, matchedLine.KgPerUnit);
        Assert.Equal(2_434m, matchedLine.PlanKgPerUnit);
        Assert.Equal(64_045_842.00m, matchedLine.LineAmount);
        Assert.Equal(64_045_842.00m, matchedLine.PlanLineAmount);
        Assert.Equal(0m, matchedLine.PriceVarianceAmount);

        // 2) Negotiated PoPrice = 25,000 -> LineAmount = 60,850,000.00, Variance = -3,195,842.00
        var poNegotiated = await _orders.UpdateAsync(poMatched.Code, new UpdatePurchaseOrderRequest(
            null, null,
            [new(plan.Lines[0].Id, 1m, 25_000m, null, null)]));

        Assert.NotNull(poNegotiated);
        Assert.Equal(60_850_000.00m, poNegotiated!.TotalAmount);
        Assert.Equal(64_045_842.00m, poNegotiated.PlanTotalAmount);
        Assert.Equal(-3_195_842.00m, poNegotiated.PriceVarianceAmount);
        var negotiatedLine = Assert.Single(poNegotiated.Lines);
        Assert.Equal(60_850_000.00m, negotiatedLine.LineAmount);
        Assert.Equal(-3_195_842.00m, negotiatedLine.PriceVarianceAmount);
    }

    [Fact]
    public async Task DualModeWeightFormula_NormalItemWithoutKgPerUnit_ComputesOrderedTimesPoPrice()
    {
        var plan = await SeedPlanAsync(
            qty: 10m,
            budgetPrice: 120_000m,
            proposalPrice: 110_000m,
            selectedPrice: 100_000m);

        // KgPerUnit = null
        var poNull = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new(plan.Lines[0].Id, 4m, 95_000m, null, null, KgPerUnit: null)],
            Installments: OneInstallment()));
        Assert.Equal(380_000.00m, poNull.TotalAmount);
        Assert.Null(poNull.Lines.Single().KgPerUnit);

        // KgPerUnit = 0 -> treated as non-weight item (Ordered * PoPrice)
        var poZero = await _orders.UpdateAsync(poNull.Code, new UpdatePurchaseOrderRequest(
            null, null,
            [new(plan.Lines[0].Id, 4m, 95_000m, null, null, KgPerUnit: 0m)]));
        Assert.Equal(380_000.00m, poZero!.TotalAmount);
        Assert.Null(poZero.Lines.Single().KgPerUnit);
    }

    private static List<PurchaseOrderInstallmentRequest> OneInstallment() =>
        [new(1, 100m, ["IV"])];

    private async Task<PurchasePlanDetailDto> SeedPlanAsync(
        decimal qty,
        decimal? budgetPrice,
        decimal? proposalPrice,
        decimal? selectedPrice,
        decimal? purchasePrice = null,
        decimal? purchaseKgPerUnit = null)
    {
        var created = await _plans.CreateAsync(new CreatePurchasePlanRequest("DA-2L", "test"), CancellationToken.None);
        var plan = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == created.Code);
        var purchaseFactor = purchaseKgPerUnit is > 0m ? purchaseKgPerUnit.Value : 1m;
        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 1,
            MaterialCode = "VT-2L",
            ProductName = "Ống thép mạ kẽm",
            Unit = "Cây",
            Quantity = qty,
            ProposalSupplierName = "NCC Alpha",
            SelectedSupplierName = "NCC Alpha",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = budgetPrice,
            BudgetAmount = budgetPrice.HasValue ? budgetPrice.Value * qty : null,
            ProposalUnitPrice = proposalPrice,
            ProposalAmount = proposalPrice.HasValue ? proposalPrice.Value * qty : null,
            SelectedUnitPrice = selectedPrice,
            SelectedAmount = selectedPrice.HasValue ? selectedPrice.Value * qty : null,
            PurchaseKgPerUnit = purchaseKgPerUnit,
            PurchaseUnitPrice = purchasePrice,
            PurchaseAmount = purchasePrice.HasValue ? purchasePrice.Value * qty * purchaseFactor : null,
        });
        _plans.RecalcTotals(plan);
        await _db.SaveChangesAsync();
        await _plans.SubmitAsync(plan.Code, CancellationToken.None);
        await _plans.ApproveL1Async(plan.Code, CancellationToken.None);
        await _plans.ApproveL2Async(plan.Code, CancellationToken.None);
        return (await _plans.GetByCodeAsync(plan.Code))!;
    }

    private void Seed()
    {
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-2L",
            ProjectName = "Dự án 2 Cấp",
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
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-2L",
            MaterialName = "Ống thép mạ kẽm",
            CategoryId = 1,
            Unit = "Cây",
            IsActive = true,
        });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    private sealed class MutableUser : ICurrentUser
    {
        private List<string> _roles = [];
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Email { get; set; } = "user@namviet.vn";
        public string Name { get; set; } = "Test User";
        public string EmployeeCode { get; set; } = "NV001";
        public int? EmployeeId { get; set; } = 1;
        public IReadOnlyList<string> Roles => _roles;
        public IReadOnlyList<string> Permissions { get; } = [];
        public bool IsAuthenticated { get; set; } = true;
        public bool IsInRole(string role) => _roles.Contains(role, StringComparer.OrdinalIgnoreCase);
        public bool HasPermission(string permission) => true;

        public void Set(string name, string email, IEnumerable<string>? roles = null)
        {
            Id = Guid.NewGuid();
            Name = name;
            Email = email;
            _roles = roles?.ToList() ?? [];
        }
    }
}
