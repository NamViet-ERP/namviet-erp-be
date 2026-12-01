using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Warehouse;

public class AdminClearCatalogTests : IDisposable
{
    private readonly WarehouseDbContext _db;

    public AdminClearCatalogTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new WarehouseDbContext(options);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    private static TestCurrentUser CreateAdminUser() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Quản trị viên",
        Roles = [RolePermissionTemplates.AdminRole],
    };

    private static TestCurrentUser CreateNonAdminUser() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Nhân viên kho",
        Roles = ["WarehouseKeeper"],
    };

    private static void AttachEmptyHttpUser(ControllerBase controller)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext()
        };
    }

    [Fact]
    public async Task ClearAll_NonAdmin_ReturnsForbidResult()
    {
        var nonAdmin = CreateNonAdminUser();

        var categoriesCtrl = new CategoriesController(_db, nonAdmin);
        AttachEmptyHttpUser(categoriesCtrl);
        Assert.IsType<ForbidResult>((await categoriesCtrl.ClearAll()).Result);

        var projectsCtrl = new ProjectsController(_db, null!, null!, null!, null!, nonAdmin);
        AttachEmptyHttpUser(projectsCtrl);
        Assert.IsType<ForbidResult>((await projectsCtrl.ClearAll()).Result);

        var suppliersCtrl = new SuppliersController(_db, null!, nonAdmin);
        AttachEmptyHttpUser(suppliersCtrl);
        Assert.IsType<ForbidResult>((await suppliersCtrl.ClearAll()).Result);

        var poCtrl = new PurchaseOrdersController(null!, null!, _db, nonAdmin);
        AttachEmptyHttpUser(poCtrl);
        Assert.IsType<ForbidResult>((await poCtrl.ClearAll()).Result);

        var importsCtrl = new ImportsController(null!, null!, null!, null!, null!, null!, _db, nonAdmin);
        AttachEmptyHttpUser(importsCtrl);
        Assert.IsType<ForbidResult>((await importsCtrl.ClearAll()).Result);

        var exportsCtrl = new ExportsController(null!, null!, null!, null!, _db, nonAdmin);
        AttachEmptyHttpUser(exportsCtrl);
        Assert.IsType<ForbidResult>((await exportsCtrl.ClearAll()).Result);

        var transfersCtrl = new TransfersController(null!, null!, null!, null!, _db, nonAdmin);
        AttachEmptyHttpUser(transfersCtrl);
        Assert.IsType<ForbidResult>((await transfersCtrl.ClearAll()).Result);

        var stocktakesCtrl = new StocktakesController(_db, nonAdmin, null!, null!);
        AttachEmptyHttpUser(stocktakesCtrl);
        Assert.IsType<ForbidResult>((await stocktakesCtrl.ClearAll()).Result);
    }

    [Fact]
    public async Task Categories_ClearAll_DeletesUnusedAndPreservesInUse()
    {
        var usedCat = new MaterialCategory { Code = "CAT-USED", Name = "Thép hình", Level = 1, IsActive = true };
        var unusedCat = new MaterialCategory { Code = "CAT-UNUSED", Name = "Phụ kiện tạm", Level = 1, IsActive = true };
        _db.MaterialCategories.AddRange(usedCat, unusedCat);
        await _db.SaveChangesAsync();

        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-001",
            MaterialName = "Thép hộp 40x80",
            CategoryId = usedCat.Id,
            Unit = "Cây",
        });
        await _db.SaveChangesAsync();

        var ctrl = new CategoriesController(_db, CreateAdminUser());
        AttachEmptyHttpUser(ctrl);

        var response = await ctrl.ClearAll();
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var dto = Assert.IsType<AdminClearResultDto>(ok.Value);

        Assert.Equal(2, dto.TotalProcessed);
        Assert.Equal(1, dto.HardDeletedCount);
        Assert.Equal(1, dto.SoftDeletedCount);

        var remaining = await _db.MaterialCategories.ToListAsync();
        Assert.Single(remaining);
        Assert.Equal("CAT-USED", remaining[0].Code);
        Assert.False(remaining[0].IsActive);
    }

    [Fact]
    public async Task Projects_ClearAll_DeletesUnusedAndPreservesInUse()
    {
        _db.Projects.AddRange(
            new Project
            {
                ProjectCode = "DA-USED",
                ProjectName = "Nhà máy Bình Dương",
                ProjectType = ProjectType.Project,
                Status = ProjectStatus.Active,
                StartDate = new DateOnly(2026, 1, 1),
            },
            new Project
            {
                ProjectCode = "DA-UNUSED",
                ProjectName = "Dự án thử nghiệm",
                ProjectType = ProjectType.Project,
                Status = ProjectStatus.Active,
                StartDate = new DateOnly(2026, 2, 1),
            });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-0001",
            TransactionType = TransactionType.Import,
            ProjectCode = "DA-USED",
            ApprovalStatus = ApprovalStatus.Approved,
            CreatedById = Guid.NewGuid(),
            CreatedByName = "Admin",
        });
        await _db.SaveChangesAsync();

        var ctrl = new ProjectsController(_db, null!, null!, null!, null!, CreateAdminUser());
        AttachEmptyHttpUser(ctrl);

        var response = await ctrl.ClearAll();
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var dto = Assert.IsType<AdminClearResultDto>(ok.Value);

        Assert.Equal(2, dto.TotalProcessed);
        Assert.Equal(1, dto.HardDeletedCount);
        Assert.Equal(1, dto.SoftDeletedCount);

        var remaining = await _db.Projects.IgnoreQueryFilters().ToListAsync();
        Assert.Single(remaining);
        Assert.Equal("DA-USED", remaining[0].ProjectCode);
    }

    [Fact]
    public async Task Suppliers_ClearAll_DeletesUnusedAndPreservesInUse()
    {
        var usedSup = new Supplier { SupplierCode = "NCC-USED", SupplierName = "Công ty Thép Hòa Phát" };
        var unusedSup = new Supplier { SupplierCode = "NCC-UNUSED", SupplierName = "Nhà cung cấp chưa giao dịch" };
        _db.Suppliers.AddRange(usedSup, unusedSup);
        await _db.SaveChangesAsync();

        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-SUP-01",
            SupplierId = usedSup.Id,
            OrderDate = new DateOnly(2026, 3, 1),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Draft,
        });
        await _db.SaveChangesAsync();

        var ctrl = new SuppliersController(_db, null!, CreateAdminUser());
        AttachEmptyHttpUser(ctrl);

        var response = await ctrl.ClearAll();
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var dto = Assert.IsType<AdminClearResultDto>(ok.Value);

        Assert.Equal(2, dto.TotalProcessed);
        Assert.Equal(1, dto.HardDeletedCount);
        Assert.Equal(1, dto.SoftDeletedCount);

        var remaining = await _db.Suppliers.IgnoreQueryFilters().ToListAsync();
        Assert.Single(remaining);
        Assert.Equal("NCC-USED", remaining[0].SupplierCode);
    }

    [Fact]
    public async Task PurchaseOrders_ClearAll_DeletesDraftAndPreservesApprovedOrLinked()
    {
        _db.PurchaseOrders.AddRange(
            new PurchaseOrder
            {
                Code = "PO-DRAFT-01",
                OrderDate = new DateOnly(2026, 4, 1),
                ApprovalStatus = PurchaseOrderApprovalStatuses.Draft,
                DeliveryStatus = PurchaseOrderDeliveryStatuses.None,
                PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            },
            new PurchaseOrder
            {
                Code = "PO-APPROVED-01",
                OrderDate = new DateOnly(2026, 4, 2),
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                DeliveryStatus = PurchaseOrderDeliveryStatuses.None,
                PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            },
            new PurchaseOrder
            {
                Code = "PO-LINKED-IMP",
                OrderDate = new DateOnly(2026, 4, 3),
                ApprovalStatus = PurchaseOrderApprovalStatuses.Draft,
                DeliveryStatus = PurchaseOrderDeliveryStatuses.None,
                PaymentStatus = PurchaseOrderPaymentStatuses.Unpaid,
            });
        _db.PurchaseOrderItems.Add(new PurchaseOrderItem
        {
            PoCode = "PO-DRAFT-01",
            Sku = "VT-001",
            Name = "Thép hộp",
            Ordered = 10,
            Unit = "Cây",
        });
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            TicketCode = "NK-LINKED",
            TransactionType = TransactionType.Import,
            ReferenceCode = "PO-LINKED-IMP",
            ApprovalStatus = ApprovalStatus.Draft,
            CreatedById = Guid.NewGuid(),
            CreatedByName = "Admin",
        });
        await _db.SaveChangesAsync();

        var ctrl = new PurchaseOrdersController(null!, null!, _db, CreateAdminUser());
        AttachEmptyHttpUser(ctrl);

        var response = await ctrl.ClearAll();
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var dto = Assert.IsType<AdminClearResultDto>(ok.Value);

        Assert.Equal(3, dto.TotalProcessed);
        Assert.Equal(1, dto.HardDeletedCount);
        Assert.Equal(2, dto.SoftDeletedCount);
        Assert.Contains("1", dto.Message);
        Assert.Contains("2", dto.Message);

        var remainingCodes = await _db.PurchaseOrders.Select(p => p.Code).OrderBy(c => c).ToListAsync();
        Assert.Equal(["PO-APPROVED-01", "PO-LINKED-IMP"], remainingCodes);
        Assert.Empty(await _db.PurchaseOrderItems.Where(i => i.PoCode == "PO-DRAFT-01").ToListAsync());
    }

    [Fact]
    public async Task Imports_ClearAll_DeletesDraftPendingRejectedAndPreservesApproved()
    {
        _db.WarehouseTransactions.AddRange(
            new WarehouseTransaction
            {
                TicketCode = "NK-DRAFT",
                TransactionType = TransactionType.Import,
                ApprovalStatus = ApprovalStatus.Draft,
                CreatedById = Guid.NewGuid(),
                CreatedByName = "Admin",
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-PENDING",
                TransactionType = TransactionType.Import,
                ApprovalStatus = ApprovalStatus.Pending,
                CreatedById = Guid.NewGuid(),
                CreatedByName = "Admin",
            },
            new WarehouseTransaction
            {
                TicketCode = "NK-APPROVED",
                TransactionType = TransactionType.Import,
                ApprovalStatus = ApprovalStatus.Approved,
                CreatedById = Guid.NewGuid(),
                CreatedByName = "Admin",
            });
        _db.WarehouseTransactionItems.AddRange(
            new WarehouseTransactionItem { TicketCode = "NK-DRAFT", MaterialCode = "VT-001", Quantity = 5 },
            new WarehouseTransactionItem { TicketCode = "NK-APPROVED", MaterialCode = "VT-001", Quantity = 10 });
        await _db.SaveChangesAsync();

        var ctrl = new ImportsController(null!, null!, null!, null!, null!, null!, _db, CreateAdminUser());
        AttachEmptyHttpUser(ctrl);

        var response = await ctrl.ClearAll();
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var dto = Assert.IsType<AdminClearResultDto>(ok.Value);

        Assert.Equal(3, dto.TotalProcessed);
        Assert.Equal(2, dto.HardDeletedCount);
        Assert.Equal(1, dto.SoftDeletedCount);

        var remaining = await _db.WarehouseTransactions.ToListAsync();
        Assert.Single(remaining);
        Assert.Equal("NK-APPROVED", remaining[0].TicketCode);

        var remainingItems = await _db.WarehouseTransactionItems.ToListAsync();
        Assert.Single(remainingItems);
        Assert.Equal("NK-APPROVED", remainingItems[0].TicketCode);
    }

    [Fact]
    public async Task Stocktakes_ClearAll_DeletesNonCompletedAndPreservesCompletedApproved()
    {
        _db.Stocktakes.AddRange(
            new Stocktake
            {
                Id = "KK-1",
                VoucherCode = "KK-0001",
                Status = "pending",
                WarehouseId = "DA-1",
                WarehouseName = "Kho 1",
                VoucherDate = new DateOnly(2026, 4, 1),
                CreatedById = Guid.NewGuid(),
                CreatedByName = "Admin",
            },
            new Stocktake
            {
                Id = "KK-2",
                VoucherCode = "KK-0002",
                Status = "approved",
                WarehouseId = "DA-1",
                WarehouseName = "Kho 1",
                VoucherDate = new DateOnly(2026, 4, 2),
                CreatedById = Guid.NewGuid(),
                CreatedByName = "Admin",
            },
            new Stocktake
            {
                Id = "KK-3",
                VoucherCode = "KK-0003",
                Status = "completed",
                WarehouseId = "DA-1",
                WarehouseName = "Kho 1",
                VoucherDate = new DateOnly(2026, 4, 3),
                CreatedById = Guid.NewGuid(),
                CreatedByName = "Admin",
            });
        _db.StocktakeItems.Add(new StocktakeItem
        {
            StocktakeId = "KK-1",
            MaterialCode = "VT-001",
            Sku = "VT-001",
            Name = "Thép hộp",
            SystemQty = 10,
            ActualQty = 9,
        });
        await _db.SaveChangesAsync();

        var ctrl = new StocktakesController(_db, CreateAdminUser(), null!, null!);
        AttachEmptyHttpUser(ctrl);

        var response = await ctrl.ClearAll();
        var ok = Assert.IsType<OkObjectResult>(response.Result);
        var dto = Assert.IsType<AdminClearResultDto>(ok.Value);

        Assert.Equal(3, dto.TotalProcessed);
        Assert.Equal(1, dto.HardDeletedCount);
        Assert.Equal(2, dto.SoftDeletedCount);

        var remaining = await _db.Stocktakes.Select(s => s.Id).OrderBy(id => id).ToListAsync();
        Assert.Equal(["KK-2", "KK-3"], remaining);
        Assert.Empty(await _db.StocktakeItems.Where(i => i.StocktakeId == "KK-1").ToListAsync());
    }

    private sealed class TestCurrentUser : ICurrentUser
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = "Test User";
        public string Email { get; set; } = "test@namviet.vn";
        public string EmployeeCode => "EMP-001";
        public int? EmployeeId => null;
        public bool IsAuthenticated => true;
        public IReadOnlyList<string> Roles { get; set; } = [];
        public IReadOnlyList<string> Permissions { get; set; } = [];
        public ClaimsPrincipal Principal => new();

        public bool IsInRole(string role) => Roles.Contains(role);
        public bool HasPermission(string permission) => true;
        public bool HasAllPermissions(params string[] permissions) => true;
        public bool HasAnyPermission(params string[] permissions) => true;
    }
}
