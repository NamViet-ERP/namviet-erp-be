using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class PurchasingEnhancementsTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new();
    private readonly PurchasePaymentService _paymentService;
    private readonly PurchaseOrderService _orderService;

    public PurchasingEnhancementsTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"pur-enh-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);

        _paymentService = new PurchasePaymentService(
            _db,
            new PurchasePaymentCodeGenerator(_db),
            _user,
            new FakeActivityEventWriter(),
            new CreatePurchasePaymentRequestValidator());

        var planService = new PurchasePlanService(
            _db, new PurchasePlanCodeGenerator(_db), _user, new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(), new UpdatePurchasePlanRequestValidator());

        _orderService = new PurchaseOrderService(
            _db, new PurchaseOrderCodeGenerator(_db), planService, _user, new FakeActivityEventWriter(),
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(), new UpdatePurchaseOrderRequestValidator());
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Dispose();
    }

    [Fact]
    public async Task CreateFromPoAsync_WithVatPercent_ComputesPreVatVatAndTotal()
    {
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-VAT-01",
            PlanCode = "KHMH-VAT-01",
            ProjectCode = "DA-VAT",
            OrderDate = new DateOnly(2026, 12, 1),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            TotalAmount = 1_000_000m,
            Installments =
            [
                new PurchaseOrderInstallment
                {
                    Id = 1,
                    PoCode = "PO-VAT-01",
                    StageNumber = 1,
                    Percent = 50m,
                    Status = PurchaseOrderInstallmentStatuses.Open,
                    RequiredDocTypes = "[]",
                },
                new PurchaseOrderInstallment
                {
                    Id = 2,
                    PoCode = "PO-VAT-01",
                    StageNumber = 2,
                    Percent = 50m,
                    Status = PurchaseOrderInstallmentStatuses.Locked,
                    RequiredDocTypes = "[]",
                }
            ]
        });
        await _db.SaveChangesAsync();

        var created = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-01",
            InvoiceNo: "HD-001",
            Amount: null,
            DueDate: new DateOnly(2026, 12, 15),
            Note: "Đợt 1 có VAT 10%",
            VatPercent: 10m));

        Assert.Equal(500_000m, created.PreVatAmount);
        Assert.Equal(10m, created.VatPercent);
        Assert.Equal(50_000m, created.VatAmount);
        Assert.Equal(550_000m, created.Amount);
    }

    [Fact]
    public async Task CreateFromPoAsync_WithExplicitVatAmount_OverridesPercentCalculation()
    {
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-VAT-02",
            PlanCode = "KHMH-VAT-02",
            ProjectCode = "DA-VAT",
            OrderDate = new DateOnly(2026, 12, 1),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            TotalAmount = 1_000_000m,
            Installments =
            [
                new PurchaseOrderInstallment
                {
                    Id = 10,
                    PoCode = "PO-VAT-02",
                    StageNumber = 1,
                    Percent = 100m,
                    Status = PurchaseOrderInstallmentStatuses.Open,
                    RequiredDocTypes = "[]",
                }
            ]
        });
        await _db.SaveChangesAsync();

        var created = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-02",
            InvoiceNo: "HD-002",
            Amount: null,
            DueDate: new DateOnly(2026, 12, 15),
            Note: null,
            VatPercent: 8m,
            VatAmount: 75_000m));

        Assert.Equal(1_000_000m, created.PreVatAmount);
        Assert.Equal(8m, created.VatPercent);
        Assert.Equal(75_000m, created.VatAmount);
        Assert.Equal(1_075_000m, created.Amount);
    }

    [Fact]
    public async Task CreateFromPoAsync_InvalidVat_ThrowsConflict()
    {
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
                PoCode: "PO-ANY",
                InvoiceNo: null,
                Amount: null,
                DueDate: new DateOnly(2026, 12, 15),
                Note: null,
                VatPercent: 120m)));

        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
                PoCode: "PO-ANY",
                InvoiceNo: null,
                Amount: null,
                DueDate: new DateOnly(2026, 12, 15),
                Note: null,
                VatAmount: -10m)));
    }

    [Fact]
    public async Task MarkPaidAsync_WithVatPushingTotalAbovePoTotal_KeepsPoPartialUntilAllStagesPaid()
    {
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-VAT-03",
            PlanCode = "KHMH-VAT-03",
            ProjectCode = "DA-VAT",
            OrderDate = new DateOnly(2026, 12, 1),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            TotalAmount = 1_000_000m,
            PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            Installments =
            [
                new PurchaseOrderInstallment { Id = 21, PoCode = "PO-VAT-03", StageNumber = 1, Percent = 80m, Status = PurchaseOrderInstallmentStatuses.Open, RequiredDocTypes = "[]" },
                new PurchaseOrderInstallment { Id = 22, PoCode = "PO-VAT-03", StageNumber = 2, Percent = 20m, Status = PurchaseOrderInstallmentStatuses.Locked, RequiredDocTypes = "[]" }
            ]
        });
        _db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "DNTT-VAT-1",
            PoCode = "PO-VAT-03",
            StageNumber = 1,
            PreVatAmount = 800_000m,
            VatPercent = 25m,
            VatAmount = 200_000m,
            Amount = 1_000_000m,
            Status = PurchasePaymentStatuses.Submitted,
            DueDate = new DateOnly(2026, 12, 15),
        });
        await _db.SaveChangesAsync();

        await _paymentService.MarkPaidAsync("DNTT-VAT-1");

        var order = await _db.PurchaseOrders.AsNoTracking().FirstAsync(o => o.Code == "PO-VAT-03");
        Assert.Equal(PurchaseOrderPaymentStatuses.Partial, order.PaymentStatus);
    }

    [Fact]
    public async Task CancelAsync_PlacedPo_FreesOrderedQtyBackToPlanLine()
    {
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-CXL",
            ProjectName = "Dự án Hủy PO",
            PmId = Guid.NewGuid(),
            PmName = "Nguyễn Văn A",
            StartDate = new DateOnly(2026, 1, 1),
        });
        var plan = new PurchasePlan
        {
            Code = "KHMH-CXL-01",
            ProjectCode = "DA-CXL",
            Status = PurchasePlanStatuses.Approved,
            Lines =
            [
                new PurchasePlanLine
                {
                    Id = 100,
                    PlanCode = "KHMH-CXL-01",
                    LineNo = 1,
                    ProductName = "Ống thép D50",
                    Unit = "Cây",
                    Quantity = 10m,
                    OrderedQty = 6m,
                    PurchaseStatus = PurchaseLineStatuses.Ordered,
                }
            ]
        };
        _db.PurchasePlans.Add(plan);
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-CXL-01",
            PlanCode = "KHMH-CXL-01",
            ProjectCode = "DA-CXL",
            OrderDate = new DateOnly(2026, 12, 1),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            OrderPlacementStatus = PurchaseOrderPlacementStatuses.Placed,
            DeliveryStatus = PurchaseOrderDeliveryStatuses.None,
            PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            Items =
            [
                new PurchaseOrderItem
                {
                    PoCode = "PO-CXL-01",
                    PlanLineId = 100,
                    Name = "Ống thép D50",
                    Unit = "Cây",
                    Ordered = 6m,
                    PoPrice = 100_000m,
                }
            ]
        });
        await _db.SaveChangesAsync();

        var cancelled = await _orderService.CancelAsync("PO-CXL-01", "NCC báo hết hàng");
        Assert.NotNull(cancelled);
        Assert.Equal(PurchaseOrderApprovalStatuses.Cancelled, cancelled!.ApprovalStatus);
        Assert.Equal(PurchaseOrderPlacementStatuses.NotPlaced, cancelled.OrderPlacementStatus);
        Assert.Contains("NCC báo hết hàng", cancelled.Note);

        var line = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == 100);
        Assert.Equal(0m, line.OrderedQty);
        Assert.Equal(PurchaseLineStatuses.NotPurchased, line.PurchaseStatus);
    }

    [Fact]
    public async Task CancelAsync_WhenDeliveredOrHasActivePayment_ThrowsConflict()
    {
        _db.PurchasePlans.AddRange(
            new PurchasePlan { Code = "KHMH-CXL-02", ProjectCode = "DA-CXL", Status = PurchasePlanStatuses.Approved },
            new PurchasePlan { Code = "KHMH-CXL-03", ProjectCode = "DA-CXL", Status = PurchasePlanStatuses.Approved });
        _db.PurchaseOrders.AddRange(
            new PurchaseOrder
            {
                Code = "PO-CXL-DELIV",
                PlanCode = "KHMH-CXL-02",
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                OrderPlacementStatus = PurchaseOrderPlacementStatuses.Placed,
                DeliveryStatus = PurchaseOrderDeliveryStatuses.Partial,
                PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            },
            new PurchaseOrder
            {
                Code = "PO-CXL-PAY",
                PlanCode = "KHMH-CXL-03",
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                OrderPlacementStatus = PurchaseOrderPlacementStatuses.Placed,
                DeliveryStatus = PurchaseOrderDeliveryStatuses.None,
                PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            });
        _db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "DNTT-CXL-1",
            PoCode = "PO-CXL-PAY",
            StageNumber = 1,
            Amount = 100_000m,
            Status = PurchasePaymentStatuses.Draft,
            DueDate = new DateOnly(2026, 12, 15),
        });
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orderService.CancelAsync("PO-CXL-DELIV", null));
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orderService.CancelAsync("PO-CXL-PAY", null));
    }

    [Fact]
    public async Task UpdateAsync_DraftPo_AllowsChangingSupplier()
    {
        var sup1 = new Supplier { Id = 1, SupplierCode = "NCC-01", SupplierName = "Công ty A", MaxDebtDays = 30, ApprovalStatus = SupplierApprovalStatuses.Approved };
        var sup2 = new Supplier { Id = 2, SupplierCode = "NCC-02", SupplierName = "Công ty B", MaxDebtDays = 45, ApprovalStatus = SupplierApprovalStatuses.Approved };
        _db.Suppliers.AddRange(sup1, sup2);
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-01",
            MaterialName = "Cáp điện",
            Unit = "Mét",
            CategoryId = 1,
            IsActive = true,
        });
        _db.PurchasePlans.Add(new PurchasePlan
        {
            Code = "KHMH-SUP-01",
            ProjectCode = "DA-SUP",
            Status = PurchasePlanStatuses.Approved,
            Lines =
            [
                new PurchasePlanLine
                {
                    Id = 200,
                    PlanCode = "KHMH-SUP-01",
                    LineNo = 1,
                    MaterialCode = "VT-01",
                    ProductName = "Cáp điện",
                    Unit = "Mét",
                    Quantity = 100m,
                    SelectedSupplierName = "Công ty B",
                }
            ]
        });
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-SUP-01",
            PlanCode = "KHMH-SUP-01",
            ProjectCode = "DA-SUP",
            SupplierId = 1,
            SupplierNameSnapshot = "Công ty A",
            SupplierPaymentTermsDays = 30,
            OrderDate = new DateOnly(2026, 12, 1),
            PaymentDueDate = new DateOnly(2026, 12, 31),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Draft,
            OrderPlacementStatus = PurchaseOrderPlacementStatuses.NotPlaced,
            Items =
            [
                new PurchaseOrderItem
                {
                    PoCode = "PO-SUP-01",
                    PlanLineId = 200,
                    MaterialCode = "VT-01",
                    Sku = "VT-01",
                    Name = "Cáp điện",
                    Unit = "Mét",
                    Ordered = 50m,
                    PoPrice = 10_000m,
                }
            ]
        });
        await _db.SaveChangesAsync();

        var updated = await _orderService.UpdateAsync("PO-SUP-01", new UpdatePurchaseOrderRequest(
            Note: "Đổi sang NCC B",
            OrderDate: new DateOnly(2026, 12, 2),
            Lines:
            [
                new CreatePurchaseOrderLineRequest(200, 50m, 11_000m, null, null)
            ],
            SupplierId: 2));

        Assert.NotNull(updated);
        Assert.Equal(2, updated!.SupplierId);
        Assert.Equal("Công ty B", updated.SupplierName);
        Assert.Equal(45, updated.SupplierPaymentTermsDays);
        Assert.Equal(new DateOnly(2026, 12, 2).AddDays(45), updated.PaymentDueDate);
    }
}
