using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public sealed class PoInstallmentSettingsTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _currentUser;
    private readonly PoInstallmentSettingsService _service;

    public PoInstallmentSettingsTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"po-installment-settings-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _currentUser = new FakeCurrentUser();
        _service = new PoInstallmentSettingsService(_db, _currentUser);
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Fact]
    public async Task GetAsync_WhenSettingAbsent_ReturnsDefault4AndDoesNotSeedDb()
    {
        var result = await _service.GetAsync();

        Assert.Equal(4, result.MaxInstallments);
        Assert.Equal(1, result.MinAllowed);
        Assert.Equal(20, result.MaxAllowed);
        Assert.Null(result.UpdatedAt);
        Assert.Null(result.UpdatedBy);
        Assert.Equal(0, await _db.WmsSettings.CountAsync());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 1)]
    [InlineData(99, 20)]
    public async Task GetAsync_WhenStoredValueOutOfRange_ClampsToAllowedRange(int stored, int expected)
    {
        _db.WmsSettings.Add(new WmsSetting
        {
            Key = WmsSettingsKeys.PoInstallmentSettings,
            Value = $"{{\"maxInstallments\":{stored}}}",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        var result = await _service.GetAsync();
        Assert.Equal(expected, result.MaxInstallments);
    }

    [Fact]
    public async Task UpdateAsync_WithValidValue_PersistsAndSetsAuditFields()
    {
        var updated = await _service.UpdateAsync(new UpdatePoInstallmentSettingsRequest(10));

        Assert.Equal(10, updated.MaxInstallments);
        Assert.Equal(1, updated.MinAllowed);
        Assert.Equal(20, updated.MaxAllowed);
        Assert.NotNull(updated.UpdatedAt);
        Assert.False(string.IsNullOrWhiteSpace(updated.UpdatedBy));

        var row = await _db.WmsSettings.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == WmsSettingsKeys.PoInstallmentSettings);
        Assert.NotNull(row);

        var reloaded = await _service.GetAsync();
        Assert.Equal(10, reloaded.MaxInstallments);
        Assert.Equal(updated.UpdatedBy, reloaded.UpdatedBy);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(21)]
    public async Task UpdateAsync_OutOfRange_ThrowsDomainRuleException(int maxInstallments)
    {
        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            _service.UpdateAsync(new UpdatePoInstallmentSettingsRequest(maxInstallments)));
        Assert.Equal("Số đợt thanh toán tối đa phải từ 1 đến 20.", ex.Message);
        Assert.Equal(0, await _db.WmsSettings.CountAsync());
    }

    [Fact]
    public async Task PurchaseSettingsInstallmentsController_EnforcesRoutesPermissionsAndValidation()
    {
        var controllerType = typeof(PurchaseSettingsInstallmentsController);
        Assert.NotNull(controllerType.GetCustomAttribute<AuthorizeAttribute>());
        var route = controllerType.GetCustomAttribute<RouteAttribute>();
        Assert.Equal("api/purchasing/settings/installments", route?.Template);

        var getMethod = controllerType.GetMethod(nameof(PurchaseSettingsInstallmentsController.Get));
        var putMethod = controllerType.GetMethod(nameof(PurchaseSettingsInstallmentsController.Update));

        var getAny = getMethod?.GetCustomAttribute<RequireAnyPermissionAttribute>();
        Assert.NotNull(getAny);
        Assert.Equal(
            PermissionPolicies.AnyName(
                "purchasing.settings.view",
                "purchasing.settings.update",
                "purchasing.orders.view",
                "purchasing.orders.create",
                "purchasing.orders.update",
                "purchasing.payments.view"),
            getAny.Policy);

        var putPerm = putMethod?.GetCustomAttribute<RequirePermissionAttribute>();
        Assert.NotNull(putPerm);
        Assert.Equal("purchasing.settings.update", putPerm.Permission);
        Assert.True(PermissionCatalog.IsValid(putPerm.Permission));

        var controller = new PurchaseSettingsInstallmentsController(_service);
        var bad = await controller.Update(new UpdatePoInstallmentSettingsRequest(25), default);
        Assert.IsType<BadRequestObjectResult>(bad.Result);
    }

    [Fact]
    public async Task PurchaseOrderService_RespectsConfiguredMaxInstallments_AndDoesNotBlockExistingPos()
    {
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-01",
            ProjectName = "Dự án Test",
            PmName = "PM",
            StartDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = ProjectStatus.Active,
        });
        _db.Suppliers.Add(new Supplier
        {
            Id = 1,
            SupplierCode = "NCC-01",
            SupplierName = "NCC Alpha",
            MaxDebtDays = 30,
            ApprovalStatus = SupplierApprovalStatuses.Approved,
        });
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-01",
            MaterialName = "Thép",
            CategoryId = 1,
            Unit = "kg",
            IsActive = true,
        });
        await _db.SaveChangesAsync();

        var plans = new PurchasePlanService(
            _db, new PurchasePlanCodeGenerator(_db), _currentUser, new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(), new UpdatePurchasePlanRequestValidator());
        var orders = new PurchaseOrderService(
            _db, new PurchaseOrderCodeGenerator(_db), plans, _currentUser, new FakeActivityEventWriter(),
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(), new UpdatePurchaseOrderRequestValidator(),
            installmentSettings: _service);

        var created = await plans.CreateAsync(new CreatePurchasePlanRequest("DA-01", "test"));
        var planEntity = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == created.Code);
        planEntity.Lines.Add(new PurchasePlanLine
        {
            PlanCode = planEntity.Code,
            LineNo = 1,
            MaterialCode = "VT-01",
            ProductName = "Thép",
            Unit = "kg",
            Quantity = 10,
            ProposalSupplierName = "NCC Alpha",
            SelectedSupplierName = "NCC Alpha",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 1000,
            BudgetAmount = 10000,
        });
        plans.RecalcTotals(planEntity);
        await _db.SaveChangesAsync();
        await plans.SubmitAsync(planEntity.Code);
        await plans.ApproveL1Async(planEntity.Code);
        await plans.ApproveL2Async(planEntity.Code);
        var plan = (await plans.GetByCodeAsync(planEntity.Code))!;

        var sixInstallments = Enumerable.Range(1, 6)
            .Select(i => new PurchaseOrderInstallmentRequest(
                i,
                i < 6 ? 16m : 20m,
                ["contract"]))
            .ToList();

        // Default max is 4 -> 6 installments rejected
        var conflict = await Assert.ThrowsAsync<PurchasingConflictException>(() => orders.CreateAsync(
            new CreatePurchaseOrderRequest(plan.Code, 1, null, null,
                [new(plan.Lines[0].Id, 5, 1000, null, null)], Installments: sixInstallments)));
        Assert.Contains("1 đến 4", conflict.Message);

        // Increase max to 6 -> 6 installments allowed
        await _service.UpdateAsync(new UpdatePoInstallmentSettingsRequest(6));
        var po = await orders.CreateAsync(
            new CreatePurchaseOrderRequest(plan.Code, 1, null, null,
                [new(plan.Lines[0].Id, 5, 1000, null, null)], Installments: sixInstallments));
        Assert.Equal(6, po.Installments.Count);

        // Lower max to 2 -> existing PO with 6 installments can still be read, have docs uploaded, and complete stage 1
        await _service.UpdateAsync(new UpdatePoInstallmentSettingsRequest(2));
        var fetched = await orders.GetByCodeAsync(po.Code);
        Assert.NotNull(fetched);
        Assert.Equal(6, fetched!.Installments.Count);

        using var ms = new MemoryStream([1, 2, 3]);
        var doc = await orders.UploadInstallmentDocumentAsync(po.Code, 1, "contract", "hd.pdf", "application/pdf", ms);
        Assert.NotNull(doc);
        var completed = await orders.CompleteInstallmentAsync(po.Code, 1);
        Assert.NotNull(completed);
        Assert.Equal(PurchaseOrderInstallmentStatuses.Completed, completed!.Status);
    }
}
