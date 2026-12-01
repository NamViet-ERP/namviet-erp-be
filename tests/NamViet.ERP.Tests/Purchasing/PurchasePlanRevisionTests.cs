using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class PurchasePlanRevisionTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new();
    private readonly PurchasePlanService _planService;

    public PurchasePlanRevisionTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"planrev-{Guid.NewGuid():N}")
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
    }

    private async Task<(PurchasePlan Plan, PurchasePlanLine Line1, PurchasePlanLine Line2)> SeedApprovedPlanAsync()
    {
        _db.Projects.Add(new Project { ProjectCode = "DA-REV-01", ProjectName = "Dự án Revision" });

        var cat = new MaterialCategory
        {
            Id = 1,
            Name = "Bulong",
            Code = "CAT-01",
            IsActive = true,
            Level = 1,
        };
        _db.MaterialCategories.Add(cat);

        _db.Materials.AddRange(
            new Material
            {
                MaterialCode = "MAT-01",
                MaterialName = "Bulong M10",
                Unit = "cái",
                CategoryId = 1,
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "MAT-02",
                MaterialName = "Bulong M12",
                Unit = "cái",
                CategoryId = 1,
                IsActive = true,
            });

        var line1 = new PurchasePlanLine
        {
            Id = 101,
            PlanCode = "KHMH-0001",
            LineNo = 1,
            LineType = PurchasePlanLineTypes.Material,
            MaterialCode = "MAT-01",
            ProductName = "Bulong M10",
            Unit = "cái",
            Quantity = 10,
            BudgetUnitPrice = 10000m,
            BudgetAmount = 100000m,
            OrderedQty = 3,
            ReceivedQty = 1,
            DefectQty = 0,
        };
        var line2 = new PurchasePlanLine
        {
            Id = 102,
            PlanCode = "KHMH-0001",
            LineNo = 2,
            LineType = PurchasePlanLineTypes.Material,
            MaterialCode = "MAT-02",
            ProductName = "Bulong M12",
            Unit = "cái",
            Quantity = 20,
            BudgetUnitPrice = 20000m,
            BudgetAmount = 400000m,
            OrderedQty = 0,
            ReceivedQty = 0,
            DefectQty = 0,
        };

        var plan = new PurchasePlan
        {
            Code = "KHMH-0001",
            ProjectCode = "DA-REV-01",
            Kind = PurchasePlanKinds.Plan,
            Status = PurchasePlanStatuses.Approved,
            IsLatestRevision = true,
            RevisionNumber = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            Lines = [line1, line2],
        };

        _db.PurchasePlans.Add(plan);
        await _db.SaveChangesAsync();
        return (plan, line1, line2);
    }

    [Fact]
    public async Task ReviseAsync_FromApprovedPlan_CreatesDraftRevisionAndBlocksDuplicate()
    {
        await SeedApprovedPlanAsync();

        var rev = await _planService.ReviseAsync("KHMH-0001");

        Assert.Equal("KHMH-0002", rev.Code);
        Assert.Equal(PurchasePlanStatuses.Draft, rev.Status);
        Assert.Equal(2, rev.RevisionNumber);
        Assert.Equal("KHMH-0001", rev.RootPlanCode);
        Assert.Equal("KHMH-0001", rev.SupersedesPlanCode);
        Assert.False(rev.IsLatestRevision);
        Assert.Equal(2, rev.Lines.Count);

        var revLine1 = rev.Lines.First(l => l.MaterialCode == "MAT-01");
        Assert.Equal(101, revLine1.SourcePlanLineId);
        Assert.Equal(3m, revLine1.OrderedQty);
        Assert.Equal(1m, revLine1.ReceivedQty);

        await Assert.ThrowsAsync<PurchasingConflictException>(
            () => _planService.ReviseAsync("KHMH-0001"));
    }

    [Fact]
    public async Task UpdateAsync_OnRevision_BlocksReducingBelowOrderedQtyOrDeletingOrderedLine()
    {
        await SeedApprovedPlanAsync();
        var rev = await _planService.ReviseAsync("KHMH-0001");

        // Attempt to reduce Quantity < OrderedQty (2 < 3)
        var reduceReq = new UpdatePurchasePlanRequest(
            Note: null,
            Status: null,
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-01",
                    ProductName: "Bulong M10",
                    Unit: "cái",
                    Quantity: 2m,
                    SourcePlanLineId: 101),
            ]);

        await Assert.ThrowsAsync<PurchasingConflictException>(
            () => _planService.UpdateAsync(rev.Code, reduceReq));

        // Attempt to delete ordered line (omit SourcePlanLineId 101)
        var deleteOrderedReq = new UpdatePurchasePlanRequest(
            Note: null,
            Status: null,
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-02",
                    ProductName: "Bulong M12",
                    Unit: "cái",
                    Quantity: 25m,
                    SourcePlanLineId: 102),
            ]);

        await Assert.ThrowsAsync<PurchasingConflictException>(
            () => _planService.UpdateAsync(rev.Code, deleteOrderedReq));

        // Valid update: increase Quantity and preserve execution quantities
        var validReq = new UpdatePurchasePlanRequest(
            Note: "Điều chỉnh SL",
            Status: null,
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-01",
                    ProductName: "Bulong M10",
                    Unit: "cái",
                    Quantity: 12m,
                    BudgetUnitPrice: 11000m,
                    BudgetAmount: 132000m,
                    SourcePlanLineId: 101),
            ]);

        var updated = await _planService.UpdateAsync(rev.Code, validReq);
        Assert.NotNull(updated);
        var updatedLine = Assert.Single(updated.Lines);
        Assert.Equal(101, updatedLine.SourcePlanLineId);
        Assert.Equal(3m, updatedLine.OrderedQty);
        Assert.Equal(1m, updatedLine.ReceivedQty);
        Assert.Equal(9m, updatedLine.RemainingOrderableQty);
    }

    [Fact]
    public async Task ApproveL2Async_OnRevision_SupersedesOldPlan_SyncsEstimateAndDraftPo_PreservesPlacedPo()
    {
        await SeedApprovedPlanAsync();

        var estimate = new PurchaseEstimate
        {
            Id = Guid.NewGuid(),
            Code = "DT-0001",
            ProjectCode = "DA-REV-01",
            Title = "Dự toán 1",
            CurrentVersion = 1,
            Status = PurchaseEstimateStatuses.Approved,
            ConvertedPlanCode = "KHMH-0001",
            CreatedById = _user.Id,
            CreatedByName = _user.Name,
            UpdatedById = _user.Id,
            UpdatedByName = _user.Name,
        };
        var estV1 = new PurchaseEstimateVersion
        {
            Id = Guid.NewGuid(),
            EstimateId = estimate.Id,
            VersionNumber = 1,
            UpdatedById = _user.Id,
            UpdatedByName = _user.Name,
            Lines =
            [
                new PurchaseEstimateLine
                {
                    MaterialCode = "MAT-01",
                    MaterialName = "Bulong M10",
                    Unit = "cái",
                    OldQty = 0,
                    NewQty = 10,
                    EstimateUnitPrice = 10000m,
                },
                new PurchaseEstimateLine
                {
                    MaterialCode = "MAT-02",
                    MaterialName = "Bulong M12",
                    Unit = "cái",
                    OldQty = 0,
                    NewQty = 20,
                    EstimateUnitPrice = 20000m,
                },
            ],
        };
        _db.PurchaseEstimates.Add(estimate);
        _db.PurchaseEstimateVersions.Add(estV1);

        var placedPo = new PurchaseOrder
        {
            Code = "PO-0001",
            PlanCode = "KHMH-0001",
            ProjectCode = "DA-REV-01",
            OrderDate = new DateOnly(2026, 11, 20),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            OrderPlacementStatus = PurchaseOrderPlacementStatuses.Placed,
            TotalAmount = 28500m,
            Items =
            [
                new PurchaseOrderItem
                {
                    PoCode = "PO-0001",
                    PlanLineId = 101,
                    MaterialCode = "MAT-01",
                    Name = "Bulong M10",
                    Unit = "cái",
                    EstPrice = 10000m,
                    PoPrice = 9500m,
                    Ordered = 3m,
                },
            ],
        };

        var draftPo = new PurchaseOrder
        {
            Code = "PO-0002",
            PlanCode = "KHMH-0001",
            ProjectCode = "DA-REV-01",
            OrderDate = new DateOnly(2026, 11, 25),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Draft,
            OrderPlacementStatus = PurchaseOrderPlacementStatuses.NotPlaced,
            TotalAmount = 162000m,
            Items =
            [
                new PurchaseOrderItem
                {
                    PoCode = "PO-0002",
                    PlanLineId = 101,
                    MaterialCode = "MAT-01",
                    Name = "Bulong M10",
                    Unit = "cái",
                    EstPrice = 10000m,
                    PoPrice = 9000m,
                    Ordered = 8m,
                },
                new PurchaseOrderItem
                {
                    PoCode = "PO-0002",
                    PlanLineId = 102,
                    MaterialCode = "MAT-02",
                    Name = "Bulong M12",
                    Unit = "cái",
                    EstPrice = 20000m,
                    PoPrice = 18000m,
                    Ordered = 5m,
                },
            ],
        };
        _db.PurchaseOrders.AddRange(placedPo, draftPo);
        await _db.SaveChangesAsync();

        // Revise & edit: MAT-01 qty 10 -> 6 (remaining 3), price 11000, rename; delete MAT-02
        var rev = await _planService.ReviseAsync("KHMH-0001");
        await _planService.UpdateAsync(rev.Code, new UpdatePurchasePlanRequest(
            Note: "Điều chỉnh SL & giá",
            Status: null,
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-01",
                    ProductName: "Bulong M10 Inox",
                    Unit: "bộ",
                    Quantity: 6m,
                    Spec: "SUS304",
                    BudgetUnitPrice: 11000m,
                    BudgetAmount: 66000m,
                    SourcePlanLineId: 101),
            ]));

        await _planService.SubmitAsync(rev.Code);
        await _planService.ApproveL1Async(rev.Code);
        var approvedRev = await _planService.ApproveL2Async(rev.Code);

        Assert.NotNull(approvedRev);
        Assert.Equal(PurchasePlanStatuses.Approved, approvedRev.Status);
        Assert.True(approvedRev.IsLatestRevision);
        var newLine1 = Assert.Single(approvedRev.Lines);

        // Old plan superseded
        var oldPlan = await _db.PurchasePlans.AsNoTracking().FirstAsync(p => p.Code == "KHMH-0001");
        Assert.Equal(PurchasePlanStatuses.Superseded, oldPlan.Status);
        Assert.False(oldPlan.IsLatestRevision);
        Assert.Equal(rev.Code, oldPlan.SupersededByPlanCode);

        // Estimate synced to v2
        var updatedEst = await _db.PurchaseEstimates.AsNoTracking().FirstAsync(e => e.Code == "DT-0001");
        Assert.Equal(2, updatedEst.CurrentVersion);
        Assert.Equal(rev.Code, updatedEst.ConvertedPlanCode);
        var estV2 = await _db.PurchaseEstimateVersions.AsNoTracking()
            .Include(v => v.Lines)
            .FirstAsync(v => v.EstimateId == updatedEst.Id && v.VersionNumber == 2);
        var estV2Line = Assert.Single(estV2.Lines);
        Assert.Equal("MAT-01", estV2Line.MaterialCode);
        Assert.Equal(10m, estV2Line.OldQty);
        Assert.Equal(6m, estV2Line.NewQty);
        Assert.Equal(11000m, estV2Line.EstimateUnitPrice);

        // Placed PO unified to new PlanCode & PlanLineId, prices & qty preserved
        var syncedPlacedPo = await _db.PurchaseOrders.AsNoTracking()
            .Include(o => o.Items)
            .FirstAsync(o => o.Code == "PO-0001");
        Assert.Equal(rev.Code, syncedPlacedPo.PlanCode);
        Assert.Equal(28500m, syncedPlacedPo.TotalAmount);
        var placedItem = Assert.Single(syncedPlacedPo.Items);
        Assert.Equal(newLine1.Id, placedItem.PlanLineId);
        Assert.Equal(3m, placedItem.Ordered);
        Assert.Equal(9500m, placedItem.PoPrice);

        // Draft PO updated: deleted line removed, remaining line capped to 3, price/spec/unit updated, TotalAmount recalculated
        var syncedDraftPo = await _db.PurchaseOrders.AsNoTracking()
            .Include(o => o.Items)
            .FirstAsync(o => o.Code == "PO-0002");
        Assert.Equal(rev.Code, syncedDraftPo.PlanCode);
        var draftItem = Assert.Single(syncedDraftPo.Items);
        Assert.Equal(newLine1.Id, draftItem.PlanLineId);
        Assert.Equal("Bulong M10 Inox", draftItem.Name);
        Assert.Equal("SUS304", draftItem.Spec);
        Assert.Equal("bộ", draftItem.Unit);
        Assert.Equal(11000m, draftItem.EstPrice);
        Assert.Equal(3m, draftItem.Ordered);
        Assert.Equal(27000m, syncedDraftPo.TotalAmount);

        // orderableOnly=true excludes Superseded plan
        var orderable = await _planService.ListAsync(1, 20, null, null, null, null, null, null, null, orderableOnly: true);
        Assert.DoesNotContain(orderable.Items, p => p.Code == "KHMH-0001");
        Assert.Contains(orderable.Items, p => p.Code == rev.Code);
    }

    [Fact]
    public async Task ListAsync_GroupByRoot_ReturnsRepresentativePerFamilyWithPendingMetadata_AndFlatWhenDisabled()
    {
        await SeedApprovedPlanAsync();
        var rev2 = await _planService.ReviseAsync("KHMH-0001");

        // Second family with no approved version: rev1 rejected, rev2 draft
        var fam2Rev1 = new PurchasePlan
        {
            Code = "KHMH-0010",
            ProjectCode = "DA-REV-01",
            Kind = PurchasePlanKinds.Plan,
            Status = PurchasePlanStatuses.Rejected,
            IsLatestRevision = false,
            RevisionNumber = 1,
            CreatedAt = DateTime.UtcNow.AddMinutes(-10),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-10),
        };
        var fam2Rev2 = new PurchasePlan
        {
            Code = "KHMH-0011",
            ProjectCode = "DA-REV-01",
            Kind = PurchasePlanKinds.Plan,
            Status = PurchasePlanStatuses.Draft,
            RootPlanCode = "KHMH-0010",
            SupersedesPlanCode = "KHMH-0010",
            IsLatestRevision = false,
            RevisionNumber = 2,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-5),
        };
        _db.PurchasePlans.AddRange(fam2Rev1, fam2Rev2);
        await _db.SaveChangesAsync();

        // groupByRoot: true -> 2 families
        var grouped = await _planService.ListAsync(
            1, 20, null, null, null, null, null, null, kind: PurchasePlanKinds.Plan, orderableOnly: false, groupByRoot: true);

        Assert.Equal(2, grouped.TotalCount);
        Assert.Equal(2, grouped.Items.Count);

        // Family 1: active approved KHMH-0001 is representative, exposes pending draft rev2
        var fam1Dto = Assert.Single(grouped.Items, i => i.Code == "KHMH-0001");
        Assert.Equal(2, fam1Dto.RevisionCount);
        Assert.Equal(rev2.Code, fam1Dto.PendingRevisionCode);
        Assert.Equal(PurchasePlanStatuses.Draft, fam1Dto.PendingRevisionStatus);

        // Family 2: no approved version -> highest RevisionNumber (KHMH-0011) is representative
        var fam2Dto = Assert.Single(grouped.Items, i => i.Code == "KHMH-0011");
        Assert.Equal(2, fam2Dto.RevisionCount);
        Assert.Null(fam2Dto.PendingRevisionCode);
        Assert.Null(fam2Dto.PendingRevisionStatus);

        // groupByRoot: false -> flat 4 rows (backward-compatible)
        var flat = await _planService.ListAsync(
            1, 20, null, null, null, null, null, null, kind: PurchasePlanKinds.Plan, orderableOnly: false, groupByRoot: false);

        Assert.Equal(4, flat.TotalCount);
        Assert.Equal(4, flat.Items.Count);
        Assert.All(flat.Items, i => Assert.Equal(1, i.RevisionCount));
    }

    [Fact]
    public async Task GetByCodeAsync_ReturnsRevisionsOrderedByRevisionNumber()
    {
        await SeedApprovedPlanAsync();
        var rev2 = await _planService.ReviseAsync("KHMH-0001");

        var rootDetail = await _planService.GetByCodeAsync("KHMH-0001");
        Assert.NotNull(rootDetail);
        Assert.NotNull(rootDetail.Revisions);
        Assert.Equal(2, rootDetail.Revisions.Count);
        Assert.Equal("KHMH-0001", rootDetail.Revisions[0].Code);
        Assert.Equal(1, rootDetail.Revisions[0].RevisionNumber);
        Assert.Equal(PurchasePlanStatuses.Approved, rootDetail.Revisions[0].Status);
        Assert.True(rootDetail.Revisions[0].IsLatestRevision);
        Assert.Equal(rev2.Code, rootDetail.Revisions[1].Code);
        Assert.Equal(2, rootDetail.Revisions[1].RevisionNumber);
        Assert.Equal(PurchasePlanStatuses.Draft, rootDetail.Revisions[1].Status);
        Assert.Equal("KHMH-0001", rootDetail.Revisions[1].SupersedesPlanCode);

        var rev2Detail = await _planService.GetByCodeAsync(rev2.Code);
        Assert.NotNull(rev2Detail);
        Assert.NotNull(rev2Detail.Revisions);
        Assert.Equal(2, rev2Detail.Revisions.Count);
        Assert.Equal(["KHMH-0001", rev2.Code], rev2Detail.Revisions.Select(r => r.Code).ToArray());
    }

    [Fact]
    public async Task UnitPriceColumns_UseNumeric28_10_AndPreserve10DecimalScale()
    {
        const decimal unitPrice10 = 18454.5454545455m;

        var lineType = _db.Model.FindEntityType(typeof(PurchasePlanLine))!;
        Assert.Equal("numeric(28,10)", lineType.FindProperty(nameof(PurchasePlanLine.BudgetUnitPrice))!.FindAnnotation("Relational:ColumnType")?.Value);
        Assert.Equal("numeric(28,10)", lineType.FindProperty(nameof(PurchasePlanLine.ProposalUnitPrice))!.FindAnnotation("Relational:ColumnType")?.Value);
        Assert.Equal("numeric(28,10)", lineType.FindProperty(nameof(PurchasePlanLine.PurchaseUnitPrice))!.FindAnnotation("Relational:ColumnType")?.Value);
        Assert.Equal("numeric(28,10)", lineType.FindProperty(nameof(PurchasePlanLine.SelectedUnitPrice))!.FindAnnotation("Relational:ColumnType")?.Value);

        var quoteType = _db.Model.FindEntityType(typeof(PurchasePlanLineQuote))!;
        Assert.Equal("numeric(28,10)", quoteType.FindProperty(nameof(PurchasePlanLineQuote.UnitPrice))!.FindAnnotation("Relational:ColumnType")?.Value);

        _db.Projects.Add(new Project { ProjectCode = "DA-PREC-01", ProjectName = "Dự án Precision" });
        _db.MaterialCategories.Add(new MaterialCategory { Id = 99, Name = "Thép", Code = "CAT-99", IsActive = true, Level = 1 });
        _db.Materials.Add(new Material { MaterialCode = "MAT-PREC-01", MaterialName = "Thép hình", Unit = "kg", CategoryId = 99, IsActive = true });
        await _db.SaveChangesAsync();

        var created = await _planService.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: "DA-PREC-01",
            Note: "Precision 10 test",
            Kind: PurchasePlanKinds.Plan,
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-PREC-01",
                    ProductName: "Thép hình",
                    Unit: "kg",
                    Quantity: 9m,
                    KgPerUnit: 169.57m,
                    BudgetUnitPrice: unitPrice10,
                    BudgetAmount: 28164035.45m,
                    ProposalUnitPrice: unitPrice10,
                    ProposalAmount: 28164035.45m,
                    PurchaseUnitPrice: unitPrice10,
                    PurchaseAmount: 28164035.45m,
                    SelectedUnitPrice: unitPrice10,
                    SelectedAmount: 28164035.45m,
                    Quotes:
                    [
                        new CreatePurchasePlanLineQuoteRequest(
                            SortOrder: 1,
                            UnitPrice: unitPrice10,
                            Amount: 28164035.45m,
                            SupplierName: "NCC Test")
                    ])
            ]));

        _db.ChangeTracker.Clear();
        var reloaded = await _planService.GetByCodeAsync(created.Code);
        Assert.NotNull(reloaded);
        var line = Assert.Single(reloaded.Lines);
        Assert.Equal(unitPrice10, line.BudgetUnitPrice);
        Assert.Equal(unitPrice10, line.ProposalUnitPrice);
        Assert.Equal(unitPrice10, line.PurchaseUnitPrice);
        Assert.Equal(unitPrice10, line.SelectedUnitPrice);
        var quote = Assert.Single(line.Quotes);
        Assert.Equal(unitPrice10, quote.UnitPrice);

        var computed = Math.Round(9m * 169.57m * line.PurchaseUnitPrice!.Value, 2, MidpointRounding.AwayFromZero);
        Assert.Equal(28164035.45m, computed);
    }

    public void Dispose() => _db.Dispose();
}
