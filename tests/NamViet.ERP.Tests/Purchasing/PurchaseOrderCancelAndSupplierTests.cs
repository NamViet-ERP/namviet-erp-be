using System.Security.Claims;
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

public class PurchaseOrderCancelAndSupplierTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly MutableCurrentUser _user = new();
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;

    public PurchaseOrderCancelAndSupplierTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"pocancel-{Guid.NewGuid():N}")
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

    private void Seed()
    {
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-01",
            ProjectName = "Dự án Test",
            Status = ProjectStatus.Active,
        });
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-001",
            MaterialName = "Cáp điện 3x2.5",
            Unit = "m",
            IsActive = true,
        });
        _db.Suppliers.AddRange(
            new Supplier
            {
                Id = 1,
                SupplierCode = "NCC-BAO-BAOSON",
                SupplierName = "CÔNG TY TNHH CÔNG NGHIỆP BẢO SƠN",
                MaxDebtDays = 30,
                ApprovalStatus = SupplierApprovalStatuses.Approved,
            },
            new Supplier
            {
                Id = 2,
                SupplierCode = "NCC-BETA",
                SupplierName = "CÔNG TY TNHH BETA",
                MaxDebtDays = 45,
                ApprovalStatus = SupplierApprovalStatuses.Approved,
            });
        _db.SaveChanges();
    }

    private async Task<PurchasePlanDetailDto> SeedApprovedPlanAsync(string supplierRef, decimal qty = 10m)
    {
        var created = await _plans.CreateAsync(new CreatePurchasePlanRequest("DA-01", "material"), CancellationToken.None);
        var plan = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == created.Code);
        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 1,
            MaterialCode = "VT-001",
            ProductName = "Cáp điện 3x2.5",
            Unit = "m",
            Quantity = qty,
            ProposalSupplierName = supplierRef,
            PurchaseSupplierName = supplierRef,
            SelectedSupplierName = supplierRef,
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

    private static List<PurchaseOrderInstallmentRequest> OneInstallment() =>
        [new PurchaseOrderInstallmentRequest(1, 100m, ["IV"])];

    [Fact]
    public async Task CreateAsync_MatchesSupplierBySupplierCode_CaseInsensitive()
    {
        var plan = await SeedApprovedPlanAsync("ncc-bao-baoson", 10m);

        var order = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code,
            SupplierId: 1,
            OrderDate: null,
            Note: null,
            Lines: [new CreatePurchaseOrderLineRequest(plan.Lines[0].Id, 4m, 1000m, null, null)],
            Installments: OneInstallment()));

        Assert.Equal(1, order.SupplierId);
        Assert.Equal("CÔNG TY TNHH CÔNG NGHIỆP BẢO SƠN", order.SupplierName);
    }

    [Fact]
    public async Task CancelAsync_PlacedPo_FreesOrderedQtyAndResetsStatus()
    {
        var plan = await SeedApprovedPlanAsync("NCC-BAO-BAOSON", 10m);
        var order = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, "Đơn ban đầu",
            [new CreatePurchaseOrderLineRequest(plan.Lines[0].Id, 6m, 1000m, null, null)],
            Installments: OneInstallment()));
        await _orders.ApproveAsync(order.Code);
        await _orders.PlaceAsync(order.Code);

        var placedLine = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id);
        Assert.Equal(6m, placedLine.OrderedQty);

        var cancelled = await _orders.CancelAsync(order.Code, "NCC báo hết hàng");
        Assert.NotNull(cancelled);
        Assert.Equal(PurchaseOrderApprovalStatuses.Cancelled, cancelled.ApprovalStatus);
        Assert.Equal(PurchaseOrderPlacementStatuses.NotPlaced, cancelled.OrderPlacementStatus);
        Assert.Contains("NCC báo hết hàng", cancelled.Note);

        var freedLine = await _db.PurchasePlanLines.AsNoTracking().FirstAsync(l => l.Id == plan.Lines[0].Id);
        Assert.Equal(0m, freedLine.OrderedQty);

        // Can create a new PO for the full 10m now
        var replacement = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new CreatePurchaseOrderLineRequest(plan.Lines[0].Id, 10m, 1000m, null, null)],
            Installments: OneInstallment()));
        Assert.Equal(10m, replacement.Lines.Single().Ordered);
    }

    [Fact]
    public async Task CancelAsync_RejectsActiveDntt()
    {
        var plan = await SeedApprovedPlanAsync("NCC-BAO-BAOSON", 10m);
        var order = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new CreatePurchaseOrderLineRequest(plan.Lines[0].Id, 5m, 1000m, null, null)],
            Installments: OneInstallment()));
        await _orders.ApproveAsync(order.Code);

        _db.PurchasePayments.Add(new PurchasePayment
        {
            Code = "DNTT-001",
            PoCode = order.Code,
            StageNumber = 1,
            Amount = 5000m,
            PreVatAmount = 5000m,
            DueDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5)),
            Status = PurchasePaymentStatuses.Draft,
        });
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _orders.CancelAsync(order.Code, "Thử hủy khi có DNTT"));
    }

    [Fact]
    public async Task UpdateAsync_DraftPo_ChangesSupplierAndUpdatesTermsAndDueDate()
    {
        var plan = await SeedApprovedPlanAsync("NCC-BAO-BAOSON", 10m);
        var orderDate = new DateOnly(2026, 12, 1);
        var order = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, orderDate, null,
            [new CreatePurchaseOrderLineRequest(plan.Lines[0].Id, 5m, 1000m, null, null)],
            Installments: OneInstallment()));

        Assert.Equal(30, order.SupplierPaymentTermsDays);
        Assert.Equal(orderDate.AddDays(30), order.PaymentDueDate);

        var trackedLine = await _db.PurchasePlanLines.FirstAsync(l => l.Id == plan.Lines[0].Id);
        trackedLine.SelectedSupplierName = "CÔNG TY TNHH BETA";
        trackedLine.PurchaseSupplierName = "CÔNG TY TNHH BETA";
        await _db.SaveChangesAsync();

        var updated = await _orders.UpdateAsync(order.Code, new UpdatePurchaseOrderRequest(
            Note: "Đổi sang NCC Beta",
            OrderDate: orderDate,
            Lines: [new CreatePurchaseOrderLineRequest(plan.Lines[0].Id, 5m, 1100m, null, null)],
            SupplierId: 2));

        Assert.NotNull(updated);
        Assert.Equal(2, updated.SupplierId);
        Assert.Equal("CÔNG TY TNHH BETA", updated.SupplierName);
        Assert.Equal(45, updated.SupplierPaymentTermsDays);
        Assert.Equal(orderDate.AddDays(45), updated.PaymentDueDate);
    }

    [Fact]
    public async Task ApproveAndPlace_WhenUserNameIsBlank_FallbackToEmail()
    {
        _user.Name = "   ";
        _user.Email = "approver@namviet.vn";

        var plan = await SeedApprovedPlanAsync("NCC-BAO-BAOSON", 10m);
        var order = await _orders.CreateAsync(new CreatePurchaseOrderRequest(
            plan.Code, 1, null, null,
            [new CreatePurchaseOrderLineRequest(plan.Lines[0].Id, 5m, 1000m, null, null)],
            Installments: OneInstallment()));

        var approved = await _orders.ApproveAsync(order.Code);
        Assert.Equal("approver@namviet.vn", approved!.ApprovedByName);

        var placed = await _orders.PlaceAsync(order.Code);
        Assert.Equal("approver@namviet.vn", placed!.PlacedByName);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    private sealed class MutableCurrentUser : ICurrentUser
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Email { get; set; } = "user@namviet.vn";
        public string Name { get; set; } = "Test User";
        public string EmployeeCode { get; set; } = "NV001";
        public int? EmployeeId { get; set; } = 1;
        public IReadOnlyList<string> Roles { get; } = [];
        public IReadOnlyList<string> Permissions { get; } = [];
        public bool IsAuthenticated { get; set; } = true;
        public bool IsInRole(string role) => false;
        public bool HasPermission(string permission) => true;
    }
}
