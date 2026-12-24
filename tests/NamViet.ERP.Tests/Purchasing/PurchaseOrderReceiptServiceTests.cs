using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class PurchaseOrderReceiptServiceTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new();
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;
    private readonly PurchaseOrderReceiptService _receipt;

    public PurchaseOrderReceiptServiceTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"po-receipt-{Guid.NewGuid():N}")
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
        _receipt = new PurchaseOrderReceiptService(_db, new FakePurchaseWarrantyService());
    }

    [Fact]
    public async Task BuildImportDraft_RespectsPendingNkReservation()
    {
        var order = await SeedPlacedOrderAsync(qty: 10, orderQty: 10);
        var poItemId = (await _db.PurchaseOrderItems.AsNoTracking()
            .FirstAsync(i => i.PoCode == order.Code)).Id;

        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-PEND-1",
            TransactionType = TransactionType.Import,
            ReferenceCode = order.Code,
            BeneficiaryProjectCode = "DA-TEST",
            ApprovalStatus = ApprovalStatus.Pending,
            Items =
            [
                new WarehouseTransactionItem
                {
                    MaterialCode = "VT-ONG",
                    MaterialNameSnapshot = "Ống thép",
                    Quantity = 7,
                    UnitPrice = 1000,
                    Notes = $"{PurchaseOrderReceiptService.PoItemNotePrefix}{poItemId}",
                },
            ],
        });
        await _db.SaveChangesAsync();

        var preview = await _receipt.PreviewImportFromPoAsync(order.Code);
        Assert.Equal(3m, preview.Lines.Single().Available);

        var dto = await _receipt.BuildImportDraftFromPoAsync(order.Code, [
            new CreateImportFromPoLineRequest(poItemId, 3),
        ]);
        Assert.Equal(3m, dto.Items[0].Qty);
        Assert.Equal(order.PlanCode, dto.PlanCode);

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _receipt.BuildImportDraftFromPoAsync(order.Code, [
                new CreateImportFromPoLineRequest(poItemId, 4),
            ]));
        Assert.Contains("chỉ còn", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BuildImportDraft_FromPlacedPo_MapsRemainingQty()
    {
        var order = await SeedPlacedOrderAsync(qty: 10, orderQty: 6);
        var dto = await _receipt.BuildImportDraftFromPoAsync(order.Code);

        Assert.Equal(order.Code, dto.ReferenceCode);
        Assert.Equal("DA-TEST", dto.Project);
        Assert.Single(dto.Items);
        Assert.Equal(6m, dto.Items[0].Qty);
        Assert.Equal("VT-ONG", dto.Items[0].Sku);
        Assert.StartsWith(PurchaseOrderReceiptService.PoItemNotePrefix, dto.Items[0].Notes);
        Assert.Equal($"Nhập kho từ {order.Code} | {order.PlanCode}", dto.Note);
        Assert.DoesNotContain("PO PO-", dto.Note);
        Assert.DoesNotContain("KHMH KHMH-", dto.Note);
    }

    [Fact]
    public async Task BuildImportDraft_FormatsNoteWithoutDuplicatePrefix_AcrossPoTypes()
    {
        var projectOrder = await SeedPlacedOrderAsync(qty: 10, orderQty: 2);
        var projectDto = await _receipt.BuildImportDraftFromPoAsync(projectOrder.Code);
        Assert.Equal($"Nhập kho từ {projectOrder.Code} | {projectOrder.PlanCode}", projectDto.Note);
        Assert.DoesNotContain("PO PO-", projectDto.Note);
        Assert.DoesNotContain("KHMH KHMH-", projectDto.Note);

        var directDto = await _receipt.BuildImportDraftFromPoAsync(
            projectOrder.Code,
            isDirectProcurement: true);
        Assert.Equal($"Xuất thẳng công trường từ {projectOrder.Code} | {projectOrder.PlanCode}", directDto.Note);
        Assert.DoesNotContain("PO PO-", directDto.Note);
        Assert.DoesNotContain("KHMH KHMH-", directDto.Note);

        var poEntity = await _db.PurchaseOrders.FirstAsync(o => o.Code == projectOrder.Code);
        poEntity.TargetScope = PurchaseTargetScopes.Factory;
        poEntity.TargetWarehouseId = "KHO-NM";
        await _db.SaveChangesAsync();

        var factoryDto = await _receipt.BuildImportDraftFromPoAsync(projectOrder.Code);
        Assert.Equal($"Nhập Kho vật tư phụ từ {projectOrder.Code} | {projectOrder.PlanCode}", factoryDto.Note);
        Assert.DoesNotContain("PO PO-", factoryDto.Note);
        Assert.DoesNotContain("KHMH KHMH-", factoryDto.Note);
    }

    [Fact]
    public async Task BuildImportDraft_RejectsWhenNotPlaced()
    {
        var plan = await SeedPlanAsync();
        var order = await _orders.CreateAsync(PoRequest(plan.Code, plan.Lines[0].Id, 2),
            CancellationToken.None);

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _receipt.BuildImportDraftFromPoAsync(order.Code));
        Assert.Contains("placed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ApplyApprovedImport_UpdatesReceivedAndDeliveryStatus()
    {
        var order = await SeedPlacedOrderAsync(qty: 10, orderQty: 8);
        var poItemId = (await _db.PurchaseOrderItems.AsNoTracking()
            .FirstAsync(i => i.PoCode == order.Code)).Id;

        var import = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-TEST-1",
            TransactionType = TransactionType.Import,
            ReferenceCode = order.Code,
            BeneficiaryProjectCode = "DA-TEST",
            ApprovalStatus = ApprovalStatus.Approved,
            Items =
            [
                new WarehouseTransactionItem
                {
                    MaterialCode = "VT-ONG",
                    MaterialNameSnapshot = "Ống thép",
                    Quantity = 5,
                    UnitPrice = 1000,
                    Notes = $"{PurchaseOrderReceiptService.PoItemNotePrefix}{poItemId}",
                },
            ],
        };

        await _receipt.ApplyApprovedImportReceiptAsync(import);
        await _db.SaveChangesAsync();

        var refreshed = await _db.PurchaseOrders
            .Include(o => o.Items)
            .FirstAsync(o => o.Code == order.Code);
        Assert.Equal(5m, refreshed.Items.Single().Received);
        Assert.Equal(PurchaseOrderDeliveryStatuses.Partial, refreshed.DeliveryStatus);

        var planLine = await _db.PurchasePlanLines.FirstAsync(l => l.Id == refreshed.Items.Single().PlanLineId);
        Assert.Equal(5m, planLine.ReceivedQty);
        Assert.Equal(PurchaseLineStatuses.PartialDelivery, planLine.PurchaseStatus);
    }

    [Fact]
    public async Task ApplyApprovedImport_CompletesWhenFullyReceived()
    {
        var order = await SeedPlacedOrderAsync(qty: 10, orderQty: 4);
        var poItemId = (await _db.PurchaseOrderItems.AsNoTracking()
            .FirstAsync(i => i.PoCode == order.Code)).Id;

        var import = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-TEST-2",
            TransactionType = TransactionType.Import,
            ReferenceCode = order.Code,
            BeneficiaryProjectCode = "DA-TEST",
            ApprovalStatus = ApprovalStatus.Approved,
            Items =
            [
                new WarehouseTransactionItem
                {
                    MaterialCode = "VT-ONG",
                    Quantity = 4,
                    UnitPrice = 1000,
                    Notes = $"{PurchaseOrderReceiptService.PoItemNotePrefix}{poItemId}",
                },
            ],
        };

        await _receipt.ApplyApprovedImportReceiptAsync(import);
        await _db.SaveChangesAsync();

        var refreshed = await _db.PurchaseOrders
            .Include(o => o.Items)
            .FirstAsync(o => o.Code == order.Code);
        Assert.Equal(4m, refreshed.Items.Single().Received);
        Assert.Equal(PurchaseOrderDeliveryStatuses.Complete, refreshed.DeliveryStatus);
    }

    [Fact]
    public async Task ApplyApprovedImport_IsIdempotent()
    {
        var order = await SeedPlacedOrderAsync(qty: 10, orderQty: 8);
        var poItemId = (await _db.PurchaseOrderItems.AsNoTracking()
            .FirstAsync(i => i.PoCode == order.Code)).Id;

        var import = ApprovedImport(order.Code, "NK-IDEM", 5, $"{PurchaseOrderReceiptService.PoItemNotePrefix}{poItemId}");

        await _receipt.ApplyApprovedImportReceiptAsync(import);
        await _db.SaveChangesAsync();
        await _receipt.ApplyApprovedImportReceiptAsync(import);
        await _db.SaveChangesAsync();

        var refreshed = await _db.PurchaseOrders
            .Include(o => o.Items)
            .FirstAsync(o => o.Code == order.Code);
        Assert.Equal(5m, refreshed.Items.Single().Received);
        Assert.Equal(PurchaseOrderDeliveryStatuses.Partial, refreshed.DeliveryStatus);
    }

    [Fact]
    public async Task ApprovedNkWithoutPoItemNotes_BlocksFurtherImportAndHealsReceived()
    {
        var order = await SeedPlacedOrderAsync(qty: 8500, orderQty: 8500);

        _db.WarehouseTransactions.Add(ApprovedImport(
            order.Code, "NK-NV-0002", 8500, notes: null));
        await _db.SaveChangesAsync();

        var preview = await _receipt.PreviewImportFromPoAsync(order.Code);
        Assert.Equal(0m, preview.Lines.Single().Available);

        var healed = await _db.PurchaseOrders.Include(o => o.Items).FirstAsync(o => o.Code == order.Code);
        Assert.Equal(8500m, healed.Items.Single().Received);
        Assert.Equal(PurchaseOrderDeliveryStatuses.Complete, healed.DeliveryStatus);

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _receipt.BuildImportDraftFromPoAsync(order.Code));
        Assert.Contains("đã nhập đủ", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Preview_IncludesGeneralWarehouseAvailableQty()
    {
        var order = await SeedPlacedOrderAsync(qty: 10, orderQty: 10);
        _db.WmsWarehouses.Add(new WmsWarehouse
        {
            Id = WmsWarehouseIds.General,
            Code = "KHO-TONG",
            Name = "Kho tổng",
            Group = "Kho tổng",
            Address = "A",
            Branch = "HCM",
            Manager = "Keeper",
            Status = "active",
        });
        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.General,
            MaterialCode = "vt-ong",
            Qty = 25,
        });
        await _db.SaveChangesAsync();

        var preview = await _receipt.PreviewImportFromPoAsync(order.Code);
        Assert.Equal(25m, preview.Lines.Single().GeneralAvailableQty);
    }

    [Fact]
    public async Task PendingNkWithoutPoItemNotes_ReservesQty()
    {
        var order = await SeedPlacedOrderAsync(qty: 10, orderQty: 10);

        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-PEND-NONOTE",
            TransactionType = TransactionType.Import,
            ReferenceCode = order.Code,
            BeneficiaryProjectCode = "DA-TEST",
            ApprovalStatus = ApprovalStatus.Pending,
            Items =
            [
                new WarehouseTransactionItem
                {
                    MaterialCode = "VT-ONG",
                    MaterialNameSnapshot = "Ống thép",
                    Quantity = 7,
                    UnitPrice = 1000,
                },
            ],
        });
        await _db.SaveChangesAsync();

        var preview = await _receipt.PreviewImportFromPoAsync(order.Code);
        Assert.Equal(3m, preview.Lines.Single().Available);
        Assert.Equal(7m, preview.Lines.Single().ReservedPending);
    }

    [Fact]
    public async Task BuildImportDraft_IgnorePoAvailability_AllowsWhenFullyReceived()
    {
        var order = await SeedPlacedOrderAsync(qty: 10, orderQty: 10);
        var poItemId = (await _db.PurchaseOrderItems.AsNoTracking()
            .FirstAsync(i => i.PoCode == order.Code)).Id;
        _db.WarehouseTransactions.Add(ApprovedImport(
            order.Code, "NK-FULL-PO", 10, $"{PurchaseOrderReceiptService.PoItemNotePrefix}{poItemId}"));
        await _db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _receipt.BuildImportDraftFromPoAsync(order.Code, [
                new CreateImportFromPoLineRequest(poItemId, 3),
            ]));
        Assert.Contains("không còn", ex.Message, StringComparison.OrdinalIgnoreCase);

        var dto = await _receipt.BuildImportDraftFromPoAsync(
            order.Code,
            [new CreateImportFromPoLineRequest(poItemId, 3)],
            isDirectProcurement: true,
            ignorePoAvailability: true);
        Assert.Equal(3m, dto.Items[0].Qty);
        Assert.True(dto.IsDirectProcurement);
    }

    [Fact]
    public async Task ApplyApprovedImport_SkipsReceived_WhenDirectFromWarehouse()
    {
        var order = await SeedPlacedOrderAsync(qty: 10, orderQty: 10);
        var poItemId = (await _db.PurchaseOrderItems.AsNoTracking()
            .FirstAsync(i => i.PoCode == order.Code)).Id;

        var import = ApprovedImport(
            order.Code, "NK-GEN-1", 4, $"{PurchaseOrderReceiptService.PoItemNotePrefix}{poItemId}");
        import.IsDirectProcurement = true;
        import.WarehouseId = "WH-GENERAL";

        await _receipt.ApplyApprovedImportReceiptAsync(import);
        await _db.SaveChangesAsync();

        var refreshed = await _db.PurchaseOrders
            .Include(o => o.Items)
            .FirstAsync(o => o.Code == order.Code);
        Assert.Equal(0m, refreshed.Items.Single().Received);

        var preview = await _receipt.PreviewImportFromPoAsync(order.Code);
        Assert.Equal(10m, preview.Lines.Single().Available);
    }

    [Fact]
    public async Task Ensure_BlocksWhenApprovedNkFulfillsOrder_EvenWithoutPoItemNotes()
    {
        var order = await SeedPlacedOrderAsync(qty: 10, orderQty: 10);
        _db.WarehouseTransactions.Add(ApprovedImport(order.Code, "NK-FULL", 10, notes: null));
        await _db.SaveChangesAsync();

        var extra = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-EXTRA",
            TransactionType = TransactionType.Import,
            ReferenceCode = order.Code,
            ApprovalStatus = ApprovalStatus.Draft,
            Items =
            [
                new WarehouseTransactionItem
                {
                    MaterialCode = "VT-ONG",
                    MaterialNameSnapshot = "Ống thép",
                    Quantity = 1,
                    UnitPrice = 1000,
                },
            ],
        };

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _receipt.EnsureImportLinesWithinPoAvailabilityAsync(extra));
        Assert.Contains("chỉ còn", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static WarehouseTransaction ApprovedImport(
        string poCode,
        string ticket,
        decimal qty,
        string? notes) =>
        new()
        {
            Id = Guid.NewGuid(),
            TicketCode = ticket,
            TransactionType = TransactionType.Import,
            ReferenceCode = poCode,
            BeneficiaryProjectCode = "DA-TEST",
            ApprovalStatus = ApprovalStatus.Approved,
            WarehouseApprovalStatus = WarehouseKeeperApprovalStatus.Approved,
            ApprovedAt = DateTime.UtcNow,
            Items =
            [
                new WarehouseTransactionItem
                {
                    MaterialCode = "VT-ONG",
                    MaterialNameSnapshot = "Ống thép",
                    Quantity = qty,
                    UnitPrice = 1000,
                    Notes = notes,
                },
            ],
        };

    private static CreatePurchaseOrderRequest PoRequest(string planCode, int planLineId, decimal qty) =>
        new(
            planCode,
            1,
            null,
            null,
            [new CreatePurchaseOrderLineRequest(planLineId, qty, 1000, null, null)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100, ["invoice"])]);

    private async Task<PurchaseOrderDetailDto> SeedPlacedOrderAsync(decimal qty, decimal orderQty)
    {
        var plan = await SeedPlanAsync(qty);
        var order = await _orders.CreateAsync(
            PoRequest(plan.Code, plan.Lines[0].Id, orderQty),
            CancellationToken.None);
        await _orders.ApproveAsync(order.Code, CancellationToken.None);
        return (await _orders.PlaceAsync(order.Code, CancellationToken.None))!;
    }

    private async Task<PurchasePlanDetailDto> SeedPlanAsync(decimal qty = 10)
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
            Quantity = qty,
            ProposalSupplierName = "NCC Alpha",
            SelectedSupplierName = "NCC Alpha",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 1000,
            BudgetAmount = 1000 * qty,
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
            MaxDebtDays = 45,
            ApprovalStatus = SupplierApprovalStatuses.Approved,
        });
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-ONG",
            MaterialName = "Ống thép",
            CategoryId = 1,
            Unit = "Cái",
            IsActive = true,
        });
        _db.SaveChanges();
    }

    [Fact]
    public async Task DualModeWeight_SteelPo_PropagatesKgPerUnit_ThroughPreviewDraftImportAndFactoryWac3()
    {
        var plan = await _plans.CreateAsync(new CreatePurchasePlanRequest("DA-TEST", "steel"), CancellationToken.None);
        var planEntity = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == plan.Code);
        planEntity.TargetScope = PurchaseTargetScopes.Factory;
        planEntity.TargetWarehouseId = WmsWarehouseIds.Factory;
        planEntity.ProjectCode = null;
        planEntity.Lines.Add(new PurchasePlanLine
        {
            PlanCode = planEntity.Code,
            LineNo = 1,
            MaterialCode = "VT-ONG",
            ProductName = "Ống thép",
            Unit = "Cây",
            Quantity = 2m,
            KgPerUnit = 2434m,
            ProposalSupplierName = "NCC Alpha",
            SelectedSupplierName = "NCC Alpha",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 26313m,
            BudgetAmount = 2m * 2434m * 26313m,
        });
        _plans.RecalcTotals(planEntity);
        await _db.SaveChangesAsync();
        await _plans.SubmitAsync(planEntity.Code, CancellationToken.None);
        await _plans.ApproveL1Async(planEntity.Code, CancellationToken.None);
        await _plans.ApproveL2Async(planEntity.Code, CancellationToken.None);

        var lineId = planEntity.Lines.First().Id;
        var createdPo = await _orders.CreateAsync(
            new CreatePurchaseOrderRequest(
                planEntity.Code,
                1,
                null,
                null,
                [new CreatePurchaseOrderLineRequest(lineId, 2m, 26313m, null, null, KgPerUnit: 2434m)],
                Installments: [new PurchaseOrderInstallmentRequest(1, 100, ["invoice"])]),
            CancellationToken.None);
        await _orders.ApproveAsync(createdPo.Code, CancellationToken.None);
        var placedPo = (await _orders.PlaceAsync(createdPo.Code, CancellationToken.None))!;

        var preview = await _receipt.PreviewImportFromPoAsync(placedPo.Code);
        var previewLine = Assert.Single(preview.Lines);
        Assert.Equal(26313m, previewLine.UnitPrice);
        Assert.Equal(2434m, previewLine.KgPerUnit);

        var inventory = new InventoryDomainService(_db);
        var imports = new ImportApplicationService(
            _db,
            inventory,
            new ProjectBudgetService(_db),
            new StocktakeFreezeGuard(_db),
            _user,
            _receipt,
            new FakePurchaseDefectApplicationService(),
            new FakeSupplierDeliveryEvaluationService(),
            new FakeFileStorage(),
            new FakeActivityEventWriter());

        var draft = await imports.CreateDraftFromPurchaseOrderAsync(placedPo.Code);
        var draftItem = Assert.Single(draft.Items);
        Assert.Equal(2434m, draftItem.KgPerUnit);
        Assert.Equal(26313m, draftItem.UnitPrice);
        Assert.Equal(128_091_684.00m, draft.TotalValue);

        var persistedItem = await _db.WarehouseTransactionItems
            .AsNoTracking()
            .FirstAsync(i => i.TicketCode == draft.VoucherCode);
        Assert.Equal(2434m, persistedItem.KgPerUnit);
        Assert.Equal(128_091_684.00m, persistedItem.TotalAmount);

        await imports.SubmitAsync(draft.Id);
        var txn = await _db.WarehouseTransactions.FirstAsync(t => t.TicketCode == draft.VoucherCode);
        txn.ReceiptEvaluation = "Đạt chuẩn";
        _db.WarehouseTransactionAttachments.AddRange(
            new WarehouseTransactionAttachment
            {
                Id = Guid.NewGuid(),
                TicketCode = txn.TicketCode,
                Kind = "photo",
                FileName = "steel.jpg",
                StorageKey = "imports/steel.jpg",
                UploadedAt = DateTime.UtcNow,
            },
            new WarehouseTransactionAttachment
            {
                Id = Guid.NewGuid(),
                TicketCode = txn.TicketCode,
                Kind = "document",
                FileName = "invoice.pdf",
                StorageKey = "imports/invoice.pdf",
                UploadedAt = DateTime.UtcNow,
            });
        await _db.SaveChangesAsync();

        var approved = await imports.ApproveAsync(draft.Id);
        Assert.NotNull(approved);
        Assert.Equal(128_091_684.00m, approved!.TotalValue);
        Assert.Equal(2434m, Assert.Single(approved.Items).KgPerUnit);

        var latestPrice = await inventory.GetFactoryLatestImportPriceAsync("VT-ONG");
        Assert.Equal(2434m * 26313m, latestPrice);
    }

    [Fact]
    public async Task DualModeWeight_NormalPo_NullKgPerUnit_UsesQtyTimesPoPrice()
    {
        var order = await SeedPlacedOrderAsync(qty: 10m, orderQty: 4m);

        var preview = await _receipt.PreviewImportFromPoAsync(order.Code);
        var previewLine = Assert.Single(preview.Lines);
        Assert.Null(previewLine.KgPerUnit);
        Assert.Equal(1000m, previewLine.UnitPrice);

        var draftDto = await _receipt.BuildImportDraftFromPoAsync(order.Code);
        var item = Assert.Single(draftDto.Items);
        Assert.Null(item.KgPerUnit);
        Assert.Equal(4000.00m, draftDto.TotalValue);
    }

    public void Dispose() => _db.Dispose();
}
