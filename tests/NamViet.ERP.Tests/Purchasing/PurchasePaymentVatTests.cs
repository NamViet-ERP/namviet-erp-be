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

    private async Task<PurchaseOrder> SeedApprovedPoWithItemsAsync(
        string code,
        decimal stage1Percent,
        decimal? stage2Percent = null)
    {
        var items = new List<PurchaseOrderItem>
        {
            new()
            {
                PoCode = code,
                Sku = "VT-001",
                Name = "Thép hình H200",
                Unit = "Cây",
                Ordered = 10m,
                PoPrice = 100_000m, // 1,000,000
            },
            new()
            {
                PoCode = code,
                Sku = "VT-002",
                Name = "Xi măng PC40",
                Unit = "Bao",
                Ordered = 20m,
                PoPrice = 50_000m, // 1,000,000
            },
            new()
            {
                PoCode = code,
                Sku = "VT-003",
                Name = "Ống nhựa PVC",
                Unit = "Cây",
                Ordered = 10m,
                PoPrice = 200_000m, // 2,000,000
            },
        };
        var total = items.Sum(i => i.Ordered * i.PoPrice); // 4,000,000

        var installments = new List<PurchaseOrderInstallment>
        {
            new()
            {
                PoCode = code,
                StageNumber = 1,
                Percent = stage1Percent,
                Status = PurchaseOrderInstallmentStatuses.Open,
                RequiredDocTypes = "[]",
            },
        };
        if (stage2Percent.HasValue)
        {
            installments.Add(new PurchaseOrderInstallment
            {
                PoCode = code,
                StageNumber = 2,
                Percent = stage2Percent.Value,
                Status = PurchaseOrderInstallmentStatuses.Locked,
                RequiredDocTypes = "[]",
            });
        }

        var po = new PurchaseOrder
        {
            Code = code,
            PlanCode = $"KHMH-{code}",
            ProjectCode = "DA-VAT",
            OrderDate = DateOnly.FromDateTime(DateTime.UtcNow),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            TotalAmount = total,
            PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            Items = items,
            Installments = installments,
        };
        _db.PurchaseOrders.Add(po);
        await _db.SaveChangesAsync();
        return po;
    }

    [Fact]
    public async Task CreateFromPoAsync_MixedVatLinesOnSingleStage_ComputesPerItemAndTotalVat()
    {
        var po = await SeedApprovedPoWithItemsAsync("PO-VAT-MIX-1", stage1Percent: 100m);
        var item1 = po.Items.First(i => i.Sku == "VT-001"); // 1,000,000 -> default 10% = 100,000
        var item2 = po.Items.First(i => i.Sku == "VT-002"); // 1,000,000 -> override 7% = 70,000
        var item3 = po.Items.First(i => i.Sku == "VT-003"); // 2,000,000 -> override 5% = 100,000

        var dto = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-MIX-1",
            InvoiceNo: "HD-MIX-01",
            Amount: null,
            DueDate: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)),
            Note: "Mixed VAT rates",
            VatPercent: 10m,
            VatScope: "stage",
            VatLines:
            [
                new CreatePurchasePaymentVatLineRequest(item2.Id, VatRate: 7m),
                new CreatePurchasePaymentVatLineRequest(item3.Id, VatRate: 5m),
            ]));

        Assert.Equal("stage", dto.VatScope);
        Assert.Equal(4_000_000m, dto.PreVatAmount);
        Assert.Equal(270_000m, dto.VatAmount);
        Assert.Equal(4_270_000m, dto.Amount);
        Assert.NotNull(dto.VatLines);
        Assert.Equal(3, dto.VatLines.Count);

        var line1 = dto.VatLines.Single(l => l.PoItemId == item1.Id);
        Assert.Null(line1.VatRate);
        Assert.Equal(100_000m, line1.VatAmount);

        var line2 = dto.VatLines.Single(l => l.PoItemId == item2.Id);
        Assert.Equal(7m, line2.VatRate);
        Assert.Equal(70_000m, line2.VatAmount);

        var line3 = dto.VatLines.Single(l => l.PoItemId == item3.Id);
        Assert.Equal(5m, line3.VatRate);
        Assert.Equal(100_000m, line3.VatAmount);
    }

    [Fact]
    public async Task CreateFromPoAsync_TwoStagePo_Stage1ZeroVat_Stage2FullPoMixedVat_Succeeds()
    {
        var po = await SeedApprovedPoWithItemsAsync("PO-VAT-MIX-2", stage1Percent: 30m, stage2Percent: 70m);
        var item2 = po.Items.First(i => i.Sku == "VT-002");
        var item3 = po.Items.First(i => i.Sku == "VT-003");
        var due = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10));

        // Stage 1: 30% deposit with 0% VAT
        var p1 = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-MIX-2",
            InvoiceNo: null,
            Amount: null,
            DueDate: due,
            Note: "Tạm ứng 30%",
            VatPercent: 0m));
        Assert.Equal(1_200_000m, p1.PreVatAmount);
        Assert.Equal(0m, p1.VatAmount);

        await _paymentService.SubmitAsync(p1.Code);
        await _paymentService.MarkPaidAsync(p1.Code);

        // Stage 2: 70% with full_po invoice & mixed VAT lines (10% default + 7% + 5%)
        var p2 = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-MIX-2",
            InvoiceNo: "HD-FULL-PO",
            Amount: null,
            DueDate: due,
            Note: "Nghiệm thu xuất hóa đơn toàn PO",
            VatPercent: 10m,
            VatScope: "full_po",
            VatLines:
            [
                new CreatePurchasePaymentVatLineRequest(item2.Id, VatRate: 7m),
                new CreatePurchasePaymentVatLineRequest(item3.Id, VatRate: 5m),
            ]));

        Assert.Equal("full_po", p2.VatScope);
        Assert.Equal(2_800_000m, p2.PreVatAmount);
        Assert.Equal(270_000m, p2.VatAmount); // 100k + 70k + 100k on full PO items
        Assert.Equal(3_070_000m, p2.Amount);
        Assert.NotNull(p2.VatLines);
        Assert.Equal(3, p2.VatLines.Count);
    }

    [Fact]
    public async Task CreateFromPoAsync_CumulativeVatExceedsPoLimit_ThrowsConflict()
    {
        await SeedApprovedPoWithItemsAsync("PO-VAT-CAP-1", stage1Percent: 30m, stage2Percent: 70m);
        var due = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10));

        // Stage 1: 30% with 10% VAT on stage -> 1,200,000 * 10% = 120,000 VAT
        var p1 = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-CAP-1",
            InvoiceNo: "HD-CAP-1",
            Amount: null,
            DueDate: due,
            Note: "Đợt 1",
            VatPercent: 10m,
            VatScope: "stage"));
        Assert.Equal(120_000m, p1.VatAmount);

        await _paymentService.SubmitAsync(p1.Code);
        await _paymentService.MarkPaidAsync(p1.Code);

        // Stage 2: mistakenly selects full_po 10% VAT (400,000) -> cumulative 520,000 > 401,000 cap
        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
                PoCode: "PO-VAT-CAP-1",
                InvoiceNo: "HD-CAP-2",
                Amount: null,
                DueDate: due,
                Note: "Đợt 2 vượt hạn mức VAT",
                VatPercent: 10m,
                VatScope: "full_po")));

        Assert.Contains("vượt quá giới hạn VAT của PO", ex.Message);
    }

    [Fact]
    public async Task CreateFromPoAsync_InvalidVatScope_ThrowsConflict()
    {
        await SeedApprovedPoWithItemsAsync("PO-VAT-SCOPE-ERR", stage1Percent: 100m);

        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
                PoCode: "PO-VAT-SCOPE-ERR",
                InvoiceNo: null,
                Amount: null,
                DueDate: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5)),
                Note: null,
                VatScope: "invalid_scope")));
    }

    [Fact]
    public async Task CreateFromPoAsync_WeightBasedPoItemWithKgPerUnit_UsesComputePoLineAmountForVatLines()
    {
        var item = new PurchaseOrderItem
        {
            PoCode = "PO-VAT-KG-1",
            Sku = "VT-KG-001",
            Name = "Thép tấm SS400",
            Unit = "Tấm",
            Ordered = 10m,
            KgPerUnit = 25m,
            PoPrice = 20_000m, // 10 * 25 * 20,000 = 5,000,000
        };
        var po = new PurchaseOrder
        {
            Code = "PO-VAT-KG-1",
            PlanCode = "KHMH-VAT-KG-1",
            ProjectCode = "DA-VAT",
            OrderDate = DateOnly.FromDateTime(DateTime.UtcNow),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            TotalAmount = 5_000_000m,
            PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            Items = [item],
            Installments =
            [
                new PurchaseOrderInstallment
                {
                    PoCode = "PO-VAT-KG-1",
                    StageNumber = 1,
                    Percent = 50m,
                    Status = PurchaseOrderInstallmentStatuses.Open,
                    RequiredDocTypes = "[]",
                },
            ],
        };
        _db.PurchaseOrders.Add(po);
        await _db.SaveChangesAsync();

        var dto = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-KG-1",
            InvoiceNo: "HD-KG-01",
            Amount: null,
            DueDate: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)),
            Note: "Vật tư tính theo kg",
            VatPercent: 10m,
            VatScope: "stage",
            VatLines:
            [
                new CreatePurchasePaymentVatLineRequest(item.Id, VatRate: 8m),
            ]));

        Assert.Equal(2_500_000m, dto.PreVatAmount);
        Assert.Equal(200_000m, dto.VatAmount); // 5,000,000 * 50% * 8% = 200,000
        Assert.Equal(2_700_000m, dto.Amount);
        Assert.NotNull(dto.VatLines);
        var line = Assert.Single(dto.VatLines);
        Assert.Equal(2_500_000m, line.PreVatAmount);
        Assert.Equal(8m, line.VatRate);
        Assert.Equal(200_000m, line.VatAmount);
    }

    [Fact]
    public async Task CreateFromPoAsync_FourStagePo_CustomVatBasePercent50WithMixedLines_ComputesExpectedVat()
    {
        // PO items: 1,000,000 + 1,000,000 + 2,000,000 = 4,000,000
        var po = await SeedApprovedPoWithItemsAsync("PO-VAT-CUSTOM-1", stage1Percent: 20m, stage2Percent: 30m);
        po.Installments.Add(new PurchaseOrderInstallment
        {
            PoCode = "PO-VAT-CUSTOM-1",
            StageNumber = 3,
            Percent = 30m,
            Status = PurchaseOrderInstallmentStatuses.Locked,
            RequiredDocTypes = "[]",
        });
        po.Installments.Add(new PurchaseOrderInstallment
        {
            PoCode = "PO-VAT-CUSTOM-1",
            StageNumber = 4,
            Percent = 20m,
            Status = PurchaseOrderInstallmentStatuses.Locked,
            RequiredDocTypes = "[]",
        });
        await _db.SaveChangesAsync();

        var item1 = po.Items.First(i => i.Sku == "VT-001"); // 1,000,000 * 50% = 500,000 @ 10% = 50,000
        var item2 = po.Items.First(i => i.Sku == "VT-002"); // 1,000,000 * 50% = 500,000 @ 7%  = 35,000
        var item3 = po.Items.First(i => i.Sku == "VT-003"); // 2,000,000 * 50% = 1,000,000 @ 5% = 50,000
        var due = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10));

        // Stage 1: 20% at 0% VAT
        var p1 = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-CUSTOM-1",
            InvoiceNo: null,
            Amount: null,
            DueDate: due,
            Note: "Đợt 1 20% không VAT",
            VatPercent: 0m));
        Assert.Equal(800_000m, p1.PreVatAmount);
        Assert.Equal(0m, p1.VatAmount);
        Assert.Equal(20m, p1.VatBasePercent);

        await _paymentService.SubmitAsync(p1.Code);
        await _paymentService.MarkPaidAsync(p1.Code);

        // Stage 2: 30% PreVatAmount, but VAT calculated on 50% (custom) with mixed rates
        var p2 = await _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
            PoCode: "PO-VAT-CUSTOM-1",
            InvoiceNo: "HD-CUSTOM-50",
            Amount: null,
            DueDate: due,
            Note: "Gộp hóa đơn 50% PO ở đợt 2",
            VatPercent: 10m,
            VatScope: "custom",
            VatBasePercent: 50m,
            VatLines:
            [
                new CreatePurchasePaymentVatLineRequest(item1.Id, VatRate: 10m),
                new CreatePurchasePaymentVatLineRequest(item2.Id, VatRate: 7m),
                new CreatePurchasePaymentVatLineRequest(item3.Id, VatRate: 5m),
            ]));

        Assert.Equal("custom", p2.VatScope);
        Assert.Equal(50m, p2.VatBasePercent);
        Assert.Equal(1_200_000m, p2.PreVatAmount); // 30% of 4,000,000
        Assert.Equal(135_000m, p2.VatAmount);      // 50,000 + 35,000 + 50,000
        Assert.Equal(1_335_000m, p2.Amount);
        Assert.NotNull(p2.VatLines);
        Assert.Equal(3, p2.VatLines.Count);
        Assert.Equal(500_000m, p2.VatLines.Single(l => l.PoItemId == item1.Id).PreVatAmount);
        Assert.Equal(500_000m, p2.VatLines.Single(l => l.PoItemId == item2.Id).PreVatAmount);
        Assert.Equal(1_000_000m, p2.VatLines.Single(l => l.PoItemId == item3.Id).PreVatAmount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    [InlineData(101d)]
    public async Task CreateFromPoAsync_CustomVatScopeWithInvalidVatBasePercent_ThrowsConflict(double? basePercent)
    {
        await SeedApprovedPoWithItemsAsync($"PO-VAT-CERR-{basePercent?.ToString() ?? "null"}", stage1Percent: 100m);
        var code = $"PO-VAT-CERR-{basePercent?.ToString() ?? "null"}";

        var ex = await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _paymentService.CreateFromPoAsync(new CreatePurchasePaymentRequest(
                PoCode: code,
                InvoiceNo: null,
                Amount: null,
                DueDate: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5)),
                Note: null,
                VatScope: "custom",
                VatBasePercent: basePercent.HasValue ? (decimal)basePercent.Value : null)));

        Assert.Contains("VatBasePercent", ex.Message);
    }

    [Fact]
    public async Task MarkPaidAsync_WhenPreVatAmountIsZero_SubtractsVatAmountSoGrossPaymentDoesNotMarkPoPaidPrematurely()
    {
        var po = new PurchaseOrder
        {
            Code = "PO-NET-VS-GROSS",
            PlanCode = "KHMH-NET-01",
            ProjectCode = "DA-NET",
            OrderDate = DateOnly.FromDateTime(DateTime.UtcNow),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            TotalAmount = 195_000m,
            PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            Installments =
            [
                new PurchaseOrderInstallment
                {
                    PoCode = "PO-NET-VS-GROSS",
                    StageNumber = 1,
                    Percent = 90m,
                    Status = PurchaseOrderInstallmentStatuses.Open,
                    RequiredDocTypes = "[]",
                },
                new PurchaseOrderInstallment
                {
                    PoCode = "PO-NET-VS-GROSS",
                    StageNumber = 2,
                    Percent = 10m,
                    Status = PurchaseOrderInstallmentStatuses.Locked,
                    RequiredDocTypes = "[]",
                },
            ],
        };
        _db.PurchaseOrders.Add(po);

        // Payment 1: PreVatAmount = 0 (legacy/manual entry), Amount = 198_000 gross, VatAmount = 18_000 -> Net = 180_000 (< 195_000)
        _db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "DNTT-NG-1",
            PoCode = po.Code,
            StageNumber = 1,
            PreVatAmount = 0m,
            VatPercent = 10m,
            VatAmount = 18_000m,
            Amount = 198_000m,
            Status = PurchasePaymentStatuses.Submitted,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        await _paymentService.MarkPaidAsync("DNTT-NG-1");

        var afterFirst = await _db.PurchaseOrders.AsNoTracking().FirstAsync(o => o.Code == po.Code);
        Assert.Equal(PurchaseOrderPaymentStatuses.Partial, afterFirst.PaymentStatus);

        // Payment 2: remaining net 15_000 + VAT 1_500 -> total net = 195_000 -> Paid
        _db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "DNTT-NG-2",
            PoCode = po.Code,
            StageNumber = 2,
            PreVatAmount = 0m,
            VatPercent = 10m,
            VatAmount = 1_500m,
            Amount = 16_500m,
            Status = PurchasePaymentStatuses.Submitted,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        await _paymentService.MarkPaidAsync("DNTT-NG-2");

        var afterSecond = await _db.PurchaseOrders.AsNoTracking().FirstAsync(o => o.Code == po.Code);
        Assert.Equal(PurchaseOrderPaymentStatuses.Paid, afterSecond.PaymentStatus);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }
}
