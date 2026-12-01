using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class PurchasePaymentVatTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new();
    private readonly PurchasePaymentService _paymentService;
    private readonly PurchaseOrderService _orderService;

    public PurchasePaymentVatTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"payvat-{Guid.NewGuid():N}")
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

    private async Task<PurchaseOrder> SeedApprovedPoAsync(string code = "PO-VAT-001", decimal total = 1_000_000m)
    {
        var po = new PurchaseOrder
        {
            Code = code,
            PlanCode = "KHMH-VAT-001",
            ProjectCode = "DA-VAT",
            OrderDate = DateOnly.FromDateTime(DateTime.UtcNow),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            TotalAmount = total,
            PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            Installments =
            [
                new PurchaseOrderInstallment
                {
                    PoCode = code,
                    StageNumber = 1,
                    Percent = 50m,
                    Status = PurchaseOrderInstallmentStatuses.Open,
                    RequiredDocTypes = "[]",
                },
                new PurchaseOrderInstallment
                {
                    PoCode = code,
                    StageNumber = 2,
                    Percent = 50m,
                    Status = PurchaseOrderInstallmentStatuses.Locked,
                    RequiredDocTypes = "[]",
                },
            ],
        };
        _db.PurchaseOrders.Add(po);
        await _db.SaveChangesAsync();
        return po;
    }

    [Fact]
    public async Task CreateFromPoAsync_WithVatPercent_ComputesPreVatVatAndTotalAmount()
    {
        await SeedApprovedPoAsync("PO-VAT-001", 1_000_000m);

        var dto = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-001",
            InvoiceNo: "HD-001",
            Amount: null,
            DueDate: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)),
            Note: "Đợt 1 có VAT 10%",
            VatPercent: 10m));

        Assert.Equal(500_000m, dto.PreVatAmount);
        Assert.Equal(10m, dto.VatPercent);
        Assert.Equal(50_000m, dto.VatAmount);
        Assert.Equal(550_000m, dto.Amount);
    }

    [Fact]
    public async Task CreateFromPoAsync_WithExplicitVatAmount_UsesRoundedExplicitVatAmount()
    {
        await SeedApprovedPoAsync("PO-VAT-002", 1_000_000m);

        var dto = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-002",
            InvoiceNo: "HD-002",
            Amount: null,
            DueDate: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)),
            Note: null,
            VatPercent: 8m,
            VatAmount: 42_345.678m));

        Assert.Equal(500_000m, dto.PreVatAmount);
        Assert.Equal(8m, dto.VatPercent);
        Assert.Equal(42_345.68m, dto.VatAmount);
        Assert.Equal(542_345.68m, dto.Amount);
    }

    [Theory]
    [InlineData(-1d, null)]
    [InlineData(101d, null)]
    [InlineData(null, -100d)]
    public async Task CreateFromPoAsync_InvalidVat_ThrowsConflict(double? vatPercent, double? vatAmount)
    {
        await SeedApprovedPoAsync("PO-VAT-003", 1_000_000m);

        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
                PoCode: "PO-VAT-003",
                InvoiceNo: null,
                Amount: null,
                DueDate: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5)),
                Note: null,
                VatPercent: vatPercent.HasValue ? (decimal)vatPercent.Value : null,
                VatAmount: vatAmount.HasValue ? (decimal)vatAmount.Value : null)));
    }

    [Fact]
    public async Task MarkPaidAsync_WithVat_SyncsPoPaymentStatusUsingPreVatAmount()
    {
        // PO total = 1,000,000; 2 stages (50% each). Even with 10% VAT, stage 1 paid is Partial (not Paid).
        await SeedApprovedPoAsync("PO-VAT-004", 1_000_000m);
        var due = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10));

        var p1 = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            "PO-VAT-004", "HD-1", null, due, null, VatPercent: 10m));
        await _paymentService.SubmitAsync(p1.Code);
        await _paymentService.MarkPaidAsync(p1.Code);

        var poAfter1 = await _orderService.GetByCodeAsync("PO-VAT-004");
        Assert.NotNull(poAfter1);
        Assert.Equal(PurchaseOrderPaymentStatuses.Partial, poAfter1.PaymentStatus);

        var p2 = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            "PO-VAT-004", "HD-2", null, due, null, VatPercent: 10m));
        await _paymentService.SubmitAsync(p2.Code);
        await _paymentService.MarkPaidAsync(p2.Code);

        var poAfter2 = await _orderService.GetByCodeAsync("PO-VAT-004");
        Assert.NotNull(poAfter2);
        Assert.Equal(PurchaseOrderPaymentStatuses.Paid, poAfter2.PaymentStatus);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }
}
