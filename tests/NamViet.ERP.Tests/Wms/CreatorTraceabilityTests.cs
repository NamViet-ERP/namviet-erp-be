using System.Security.Claims;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Api.Hubs;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Application.Transactions;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Handlers;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Services;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Wms;

public sealed class CreatorTraceabilityTests : IAsyncDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly IdentityDbContext _identityDb;
    private readonly MutableUser _user = new();
    private readonly InventoryDomainService _inventory;
    private readonly StocktakeFreezeGuard _freeze;
    private readonly FakeFileStorage _fileStorage = new();
    private readonly ActivityEventWriter _activity;
    private readonly ImportApplicationService _imports;
    private readonly ExportApplicationService _exports;
    private readonly TransferApplicationService _transfers;
    private readonly ExportReturnApplicationService _returns;
    private readonly StocktakesController _stocktakes;
    private readonly PurchaseDefectApplicationService _defects;
    private readonly PurchaseContractService _contracts;
    private readonly PurchasePlanService _plans;
    private readonly PurchaseOrderService _orders;
    private readonly PurchasePaymentService _payments;
    private readonly PurchaseEstimateService _estimates;
    private readonly WmsReportService _reports;
    private readonly WmsNotificationService _notifications;
    private readonly WmsVoucherExcelExportService _excel = new();

    public CreatorTraceabilityTests()
    {
        var dbName = $"creator-trace-{Guid.NewGuid():N}";
        var whOptions = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(whOptions);

        var idOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase($"{dbName}-id")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _identityDb = new IdentityDbContext(idOptions);

        _inventory = new InventoryDomainService(_db);
        _freeze = new StocktakeFreezeGuard(_db);
        _activity = new ActivityEventWriter(_db, _user, new NoOpActivityHubContext());

        var warrantyStub = new FakePurchaseWarrantyService();
        var poReceipt = new PurchaseOrderReceiptService(_db, warrantyStub);

        _defects = new PurchaseDefectApplicationService(
            _db, _user, _fileStorage, _inventory, _activity);

        _imports = new ImportApplicationService(
            _db,
            _inventory,
            new FakeProjectBudgetService(),
            _freeze,
            _user,
            poReceipt,
            _defects,
            new FakeSupplierDeliveryEvaluationService(),
            _fileStorage,
            _activity);

        _exports = new ExportApplicationService(
            _db,
            _inventory,
            _freeze,
            _user,
            new FakeWmsCatalogQueryService(),
            _imports,
            _activity);

        _transfers = new TransferApplicationService(
            _db,
            _inventory,
            _freeze,
            _user,
            _activity);

        _returns = new ExportReturnApplicationService(
            _db,
            _inventory,
            _freeze,
            _user,
            _fileStorage,
            _activity);

        var stocktakeApp = new StocktakeApplicationService(_db, _inventory);
        var projectAccess = new ProjectWarehouseAccessService(_db, _user);
        _stocktakes = new StocktakesController(_db, _user, projectAccess, stocktakeApp, _inventory, _activity);

        _contracts = new PurchaseContractService(_db, _fileStorage, _user, _activity);

        _plans = new PurchasePlanService(
            _db,
            new PurchasePlanCodeGenerator(_db),
            _user,
            _activity,
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator(),
            _inventory);

        _orders = new PurchaseOrderService(
            _db,
            new PurchaseOrderCodeGenerator(_db),
            _plans,
            _user,
            _activity,
            _fileStorage,
            new CreatePurchaseOrderRequestValidator(),
            new UpdatePurchaseOrderRequestValidator(),
            _inventory);

        _payments = new PurchasePaymentService(
            _db,
            new PurchasePaymentCodeGenerator(_db),
            _user,
            _activity,
            new CreatePurchasePaymentRequestValidator());

        _estimates = new PurchaseEstimateService(
            _db,
            _identityDb,
            _user,
            new PurchasePlanCodeGenerator(_db),
            _plans,
            _activity);

        _reports = new WmsReportService(_db);
        _notifications = new WmsNotificationService(_db, _user);

        SeedBaseline();
    }

    private void SeedBaseline()
    {
        _db.WmsSettings.AddRange(
            new WmsSetting { Key = WmsSettingsKeys.GeneralWarehouseId, Value = WmsWarehouseIds.General },
            new WmsSetting { Key = WmsSettingsKeys.FactoryWarehouseId, Value = WmsWarehouseIds.Factory });

        _db.WmsWarehouses.AddRange(
            new WmsWarehouse
            {
                Id = WmsWarehouseIds.General,
                Code = "KHO-TONG",
                Name = "Kho tồn",
                Group = "Kho tồn",
                Status = "active",
            },
            new WmsWarehouse
            {
                Id = WmsWarehouseIds.Factory,
                Code = "KHO-VTP",
                Name = "Kho vật tư phụ",
                Group = "Kho vật tư phụ",
                Status = "active",
            });

        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-TRACE-01",
            ProjectName = "Dự án Truy vết Người lập",
            PmName = "Nguyễn Văn Quản Lý",
            StartDate = new DateOnly(2026, 1, 1),
            Status = ProjectStatus.Active,
        });

        _db.MaterialCategories.Add(new MaterialCategory
        {
            Id = 1,
            Code = "CAT-01",
            Name = "Vật tư cơ khí",
            Level = 1,
            IsActive = true,
        });

        _db.Materials.Add(new Material
        {
            MaterialCode = "MAT-TRACE-01",
            MaterialName = "Ống thép đúc DN100",
            CategoryId = 1,
            Unit = "Cây",
            IsActive = true,
        });

        _db.Suppliers.Add(new Supplier
        {
            Id = 1,
            SupplierCode = "NCC-HP",
            SupplierName = "Công ty Cổ phần Thép Hòa Phát",
            MaxDebtDays = 30,
            ApprovalStatus = SupplierApprovalStatuses.Approved,
        });

        _db.ProjectInventories.Add(new ProjectInventory
        {
            ProjectCode = "DA-TRACE-01",
            MaterialCode = "MAT-TRACE-01",
            ActualImportQty = 100m,
        });

        _db.WarehouseInventories.Add(new WarehouseInventory
        {
            WarehouseId = WmsWarehouseIds.General,
            MaterialCode = "MAT-TRACE-01",
            Qty = 100m,
        });

        _db.SaveChanges();
    }

    public ValueTask DisposeAsync()
    {
        _identityDb.Dispose();
        return _db.DisposeAsync();
    }

    // ---------- Criterion 1: Server-Derived Creator Identity & Anti-Spoof ----------

    [Fact]
    public async Task Criterion1_AuthenticatedUser_IgnoresSpoofedCreatedBy_OnAllWmsVouchers_AndHandler()
    {
        var realCreatorId = Guid.NewGuid();
        _user.SetAuthenticated(realCreatorId, "Nguyễn Văn Thủ Kho Thật", "thukho@mayzer.vn");

        var importDto = await _imports.CreateAsync(new CreateImportDto(
            VoucherCode: "",
            Date: "20/12/2026",
            Supplier: "Công ty Cổ phần Thép Hòa Phát",
            ReferenceCode: "",
            TotalValue: 2_000_000m,
            Status: "draft",
            WarehouseApproval: "pending",
            ApprovedBy: "",
            WarehouseKeeper: "Nguyễn Văn Thủ Kho Thật",
            Items: [new ImportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 2m, "Cây", 1_000_000m)],
            CreatedBy: "Hacker Giả Mạo",
            Note: "Test anti-spoof import",
            WarehouseId: WmsWarehouseIds.General,
            IsDirectProcurement: false,
            Project: "DA-TRACE-01"));
        Assert.Equal("Nguyễn Văn Thủ Kho Thật", importDto.CreatedBy);

        var exportDto = await _exports.CreateAsync(new CreateExportDto(
            VoucherCode: "",
            Date: "20/12/2026",
            SoCode: "SO-TRACE-01",
            Customer: "Ban Chỉ Huy Công Trường",
            WarehouseId: "",
            Items: [new ExportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 5m, "Cây")],
            Status: "pending",
            CreatedBy: "Hacker Xuất Kho",
            Note: "Test anti-spoof export",
            Project: "DA-TRACE-01"));
        Assert.Equal("Nguyễn Văn Thủ Kho Thật", exportDto.CreatedBy);
        var approvedExport = await _exports.ApproveAsync(exportDto.Id);
        Assert.NotNull(approvedExport);

        var transferDto = await _transfers.CreateAsync(new CreateTransferDto(
            VoucherCode: "",
            Date: "20/12/2026",
            FromWarehouseId: "DA-TRACE-01",
            ToWarehouseId: WmsWarehouseIds.General,
            Items: [new TransferItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 2m, "Cây")],
            Status: "draft",
            CreatedBy: "Hacker Chuyển Kho",
            Note: "Test anti-spoof transfer",
            Project: "DA-TRACE-01",
            ToProject: null));
        Assert.Equal("Nguyễn Văn Thủ Kho Thật", transferDto.CreatedBy);

        var returnDto = await _returns.CreateAsync(new CreateExportReturnDto(
            VoucherCode: "",
            Date: "20/12/2026",
            SourceExportId: approvedExport!.Id,
            Items: [new ExportReturnItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 1m, "Cây")],
            Status: "draft",
            CreatedBy: "Hacker Hoàn Trả",
            Note: "Test anti-spoof return",
            Project: "DA-TRACE-01"));
        Assert.Equal("Nguyễn Văn Thủ Kho Thật", returnDto.CreatedBy);

        var stocktakeRes = await _stocktakes.Create(new CreateStocktakeDto(
            VoucherCode: null,
            Date: "20/12/2026",
            CreatedBy: "Hacker Kiểm Kê",
            Status: "pending",
            WarehouseId: "DA-TRACE-01",
            WarehouseName: "Dự án Truy vết Người lập",
            Condition: "counting",
            IsFrozen: false,
            Note: "Test anti-spoof stocktake",
            Items: [new StocktakeItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 0m, 95m, 0m)]), default);
        var stocktakeDto = Assert.IsType<StocktakeDto>(Assert.IsType<OkObjectResult>(stocktakeRes.Result).Value);
        Assert.Equal("Nguyễn Văn Thủ Kho Thật", stocktakeDto.CreatedBy);

        var handler = new CreateTransactionHandler(_db, _user);
        var handlerDto = await handler.Handle(new CreateTransactionCommand(new CreateTransactionRequest(
            TransactionType.Import,
            "DA-TRACE-01",
            1,
            null,
            null,
            "Handler test",
            [new TransactionItemRequest("MAT-TRACE-01", 1m, 100_000m, null, null)])), default);
        Assert.Equal("Nguyễn Văn Thủ Kho Thật", handlerDto.CreatedByName);

        var entities = await _db.WarehouseTransactions.AsNoTracking().ToListAsync();
        Assert.All(entities, e =>
        {
            Assert.Equal(realCreatorId, e.CreatedById);
            Assert.Equal("Nguyễn Văn Thủ Kho Thật", e.CreatedByName);
        });
        var savedStocktake = await _db.Stocktakes.AsNoTracking().SingleAsync(s => s.Id == stocktakeDto.Id);
        Assert.Equal(realCreatorId, savedStocktake.CreatedById);
        Assert.Equal("Nguyễn Văn Thủ Kho Thật", savedStocktake.CreatedByName);
    }

    [Fact]
    public void Criterion1_CreatedByResolver_HandlesAuthenticatedAndUnauthenticatedFallbacks()
    {
        var anon = new MutableUser();
        anon.SetUnauthenticated("Spoofed Name");
        Assert.Equal(CreatedByResolver.SystemFallbackName, CreatedByResolver.Resolve(anon));
        Assert.Equal("Legacy Fallback", CreatedByResolver.Resolve(anon, "Legacy Fallback"));
        Assert.Null(CreatedByResolver.ResolveId(anon));

        var emailOnly = new MutableUser();
        var id = Guid.NewGuid();
        emailOnly.SetAuthenticated(id, "   ", "fallback@mayzer.vn");
        Assert.Equal("fallback@mayzer.vn", CreatedByResolver.Resolve(emailOnly));
        Assert.Equal(id, CreatedByResolver.ResolveId(emailOnly));
    }

    // ---------- Criterion 2: Immutable Creator on Update ----------

    [Fact]
    public async Task Criterion2_UpdateOperations_NeverOverwriteOriginalCreatedByIdOrName()
    {
        var creatorId = Guid.NewGuid();
        _user.SetAuthenticated(creatorId, "Trần Văn Người Lập Đầu", "creator@mayzer.vn");

        var importDto = await _imports.CreateAsync(new CreateImportDto(
            "", "20/12/2026", "Công ty Cổ phần Thép Hòa Phát", "", 2_000_000m,
            "draft", "pending", "", "Trần Văn Người Lập Đầu",
            [new ImportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 2m, "Cây", 1_000_000m)],
            null, "Initial import", WmsWarehouseIds.General, false, "DA-TRACE-01"));

        var exportDto = await _exports.CreateAsync(new CreateExportDto(
            "", "20/12/2026", "SO-IMM-01", "Khách A", "",
            [new ExportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 5m, "Cây")],
            "pending", null, "Initial export", "DA-TRACE-01"));

        var approvedExportForReturn = await _exports.CreateAsync(new CreateExportDto(
            "", "20/12/2026", "SO-IMM-02", "Khách B", "",
            [new ExportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 6m, "Cây")],
            "pending", null, "For return", "DA-TRACE-01"));
        await _exports.ApproveAsync(approvedExportForReturn.Id);

        var returnDto = await _returns.CreateAsync(new CreateExportReturnDto(
            "", "20/12/2026", approvedExportForReturn.Id,
            [new ExportReturnItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 2m, "Cây")],
            "draft", null, "Initial return", "DA-TRACE-01"));

        var transferDto = await _transfers.CreateAsync(new CreateTransferDto(
            "", "20/12/2026", "DA-TRACE-01", WmsWarehouseIds.General,
            [new TransferItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 2m, "Cây")],
            "draft", null, "Initial transfer", "DA-TRACE-01", null));

        var stRes = await _stocktakes.Create(new CreateStocktakeDto(
            null, "20/12/2026", null, "pending", "DA-TRACE-01", "Dự án Truy vết Người lập",
            "counting", false, "Initial stocktake",
            [new StocktakeItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 0m, 80m, 0m)]), default);
        var stocktakeDto = Assert.IsType<StocktakeDto>(Assert.IsType<OkObjectResult>(stRes.Result).Value);

        // Switch user to a second editor attempting to hijack CreatedBy
        var editorId = Guid.NewGuid();
        _user.SetAuthenticated(editorId, "Lê Thị Người Sửa", "editor@mayzer.vn");

        var updatedImport = await _imports.UpdateAsync(importDto.Id, new CreateImportDto(
            importDto.VoucherCode, "21/12/2026", "Công ty Cổ phần Thép Hòa Phát", "", 3_000_000m,
            "draft", "pending", "", "Lê Thị Người Sửa",
            [new ImportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 3m, "Cây", 1_000_000m)],
            "Lê Thị Người Sửa", "Edited import", WmsWarehouseIds.General, false, "DA-TRACE-01"));
        Assert.Equal("Trần Văn Người Lập Đầu", updatedImport!.CreatedBy);

        var updatedExport = await _exports.UpdateAsync(exportDto.Id, new CreateExportDto(
            exportDto.VoucherCode, "21/12/2026", "SO-IMM-01", "Khách A", "",
            [new ExportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 4m, "Cây")],
            "pending", "Lê Thị Người Sửa", "Edited export", "DA-TRACE-01"));
        Assert.Equal("Trần Văn Người Lập Đầu", updatedExport!.CreatedBy);

        var updatedTransfer = await _transfers.UpdateAsync(transferDto.Id, new CreateTransferDto(
            transferDto.VoucherCode, "21/12/2026", "DA-TRACE-01", WmsWarehouseIds.General,
            [new TransferItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 3m, "Cây")],
            "draft", "Lê Thị Người Sửa", "Edited transfer", "DA-TRACE-01", null));
        Assert.Equal("Trần Văn Người Lập Đầu", updatedTransfer!.CreatedBy);

        var updatedReturn = await _returns.UpdateAsync(returnDto.Id, new CreateExportReturnDto(
            returnDto.VoucherCode, "21/12/2026", approvedExportForReturn.Id,
            [new ExportReturnItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 3m, "Cây")],
            "draft", "Lê Thị Người Sửa", "Edited return", "DA-TRACE-01"));
        Assert.Equal("Trần Văn Người Lập Đầu", updatedReturn!.CreatedBy);

        var updatedStRes = await _stocktakes.Update(stocktakeDto.Id, stocktakeDto with
        {
            CreatedBy = "Lê Thị Người Sửa",
            Note = "Edited stocktake",
        }, default);
        var updatedSt = Assert.IsType<StocktakeDto>(Assert.IsType<OkObjectResult>(updatedStRes.Result).Value);
        Assert.Equal("Trần Văn Người Lập Đầu", updatedSt.CreatedBy);

        var savedSt = await _db.Stocktakes.AsNoTracking().SingleAsync(s => s.Id == stocktakeDto.Id);
        Assert.Equal(creatorId, savedSt.CreatedById);
        Assert.Equal("Trần Văn Người Lập Đầu", savedSt.CreatedByName);
    }

    // ---------- Criterion 3: PurchaseContract Creator Persistence & Mapping ----------

    [Fact]
    public async Task Criterion3_PurchaseContract_PersistsCreator_OnCreateAndPoImport_AndPreservesOnUpdate()
    {
        var creatorId = Guid.NewGuid();
        _user.SetAuthenticated(creatorId, "Phạm Thị Hợp Đồng", "contract@mayzer.vn");

        var created = await _contracts.CreateAsync(new CreatePurchaseContractRequest(
            ContractNo: "HD-2026/NV-001",
            Title: "Hợp đồng cung cấp ống thép DN100",
            PoCode: null,
            ProjectCode: "DA-TRACE-01",
            SupplierId: 1,
            Status: PurchaseContractStatuses.Draft,
            SignedDate: new DateOnly(2026, 12, 15),
            EffectiveFrom: new DateOnly(2026, 12, 15),
            EffectiveTo: new DateOnly(2027, 6, 15),
            Amount: 250_000_000m,
            Note: "Hợp đồng gốc"));

        Assert.Equal("Phạm Thị Hợp Đồng", created.CreatedByName);
        var entity = await _db.PurchaseContracts.AsNoTracking().SingleAsync(c => c.Id == created.Id);
        Assert.Equal(creatorId, entity.CreatedById);
        Assert.Equal("Phạm Thị Hợp Đồng", entity.CreatedByName);

        // Update by another user must preserve original creator
        _user.SetAuthenticated(Guid.NewGuid(), "Người Cập Nhật Khác", "other@mayzer.vn");
        var updated = await _contracts.UpdateAsync(created.Id, new UpdatePurchaseContractRequest(
            ContractNo: null,
            Title: "Hợp đồng cung cấp ống thép DN100 (điều chỉnh)",
            PoCode: null,
            ProjectCode: null,
            SupplierId: null,
            Status: PurchaseContractStatuses.Active,
            SignedDate: null,
            EffectiveFrom: null,
            EffectiveTo: null,
            Amount: null,
            Note: "Cập nhật ghi chú"));
        Assert.NotNull(updated);
        Assert.Equal("Phạm Thị Hợp Đồng", updated!.CreatedByName);

        // ImportFromPoAttachmentsAsync populates CreatedById & CreatedByName from currentUser
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-CT-001",
            PlanCode = "KHMH-CT-001",
            ProjectCode = "DA-TRACE-01",
            SupplierId = 1,
            SupplierNameSnapshot = "Công ty Cổ phần Thép Hòa Phát",
            OrderDate = new DateOnly(2026, 12, 15),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
        });
        _db.PurchaseOrderAttachments.Add(new PurchaseOrderAttachment
        {
            Id = Guid.NewGuid(),
            PoCode = "PO-CT-001",
            DocType = PurchaseOrderAttachmentDocTypes.Contract,
            FileName = "HopDong-PO-CT-001.pdf",
            StorageKey = "purchasing/orders/PO-CT-001/contract.pdf",
            UploadedAt = DateTime.UtcNow,
            UploadedByName = "Nhân viên Upload PO",
        });
        await _db.SaveChangesAsync();

        var importerId = Guid.NewGuid();
        _user.SetAuthenticated(importerId, "Vũ Minh Đồng Bộ HĐ", "sync@mayzer.vn");
        var importResult = await _contracts.ImportFromPoAttachmentsAsync();
        Assert.Equal(1, importResult.Imported);

        var importedContract = await _db.PurchaseContracts.AsNoTracking()
            .SingleAsync(c => c.PoCode == "PO-CT-001");
        Assert.Equal(importerId, importedContract.CreatedById);
        Assert.Equal("Vũ Minh Đồng Bộ HĐ", importedContract.CreatedByName);
        Assert.Equal("Nhân viên Upload PO", importedContract.UploadedByName);

        var list = await _contracts.ListAsync(1, 20, null, null, "PO-CT-001", null, null);
        Assert.Equal("Vũ Minh Đồng Bộ HĐ", Assert.Single(list.Items).CreatedByName);
    }

    // ---------- Criterion 4: ActivityEvents Creation Audit Trail & WmsNotificationService ----------

    [Fact]
    public async Task Criterion4_AllVouchersAndPurchasingDocs_WriteCreationActivityEvents_AndMapInNotificationHistory()
    {
        var actorId = Guid.NewGuid();
        _user.SetAuthenticated(actorId, "Đặng Hoàng Kiểm Tra", "audit@mayzer.vn");

        // 1. Standalone Import (wms)
        var standaloneImport = await _imports.CreateAsync(new CreateImportDto(
            "", "20/12/2026", "Công ty Cổ phần Thép Hòa Phát", "", 1_000_000m,
            "draft", "pending", "", "Đặng Hoàng Kiểm Tra",
            [new ImportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 1m, "Cây", 1_000_000m)],
            null, "Standalone NK", WmsWarehouseIds.General, false, "DA-TRACE-01"));

        // 2. Purchasing-linked Import (purchasing)
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-ACT-01",
            PlanCode = "KHMH-ACT-01",
            ProjectCode = "DA-TRACE-01",
            SupplierId = 1,
            SupplierNameSnapshot = "Công ty Cổ phần Thép Hòa Phát",
            OrderDate = new DateOnly(2026, 12, 15),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            OrderPlacementStatus = PurchaseOrderPlacementStatuses.Placed,
            Items =
            [
                new PurchaseOrderItem
                {
                    PoCode = "PO-ACT-01",
                    MaterialCode = "MAT-TRACE-01",
                    Sku = "MAT-TRACE-01",
                    Name = "Ống thép đúc DN100",
                    Unit = "Cây",
                    Ordered = 10m,
                    PoPrice = 1_000_000m,
                }
            ]
        });
        await _db.SaveChangesAsync();

        var poImport = await _imports.CreateAsync(new CreateImportDto(
            "", "20/12/2026", "Công ty Cổ phần Thép Hòa Phát", "PO-ACT-01", 2_000_000m,
            "draft", "pending", "", "Đặng Hoàng Kiểm Tra",
            [new ImportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 2m, "Cây", 1_000_000m)],
            null, "PO NK", WmsWarehouseIds.General, false, "DA-TRACE-01", PlanCode: "KHMH-ACT-01"));

        // 3. Export
        var exp = await _exports.CreateAsync(new CreateExportDto(
            "", "20/12/2026", "SO-ACT-01", "Công trình A", "",
            [new ExportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 3m, "Cây")],
            "pending", null, "XK", "DA-TRACE-01"));
        await _exports.ApproveAsync(exp.Id);

        // 4. Transfer
        var tr = await _transfers.CreateAsync(new CreateTransferDto(
            "", "20/12/2026", "DA-TRACE-01", WmsWarehouseIds.General,
            [new TransferItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 1m, "Cây")],
            "draft", null, "CK", "DA-TRACE-01", null));

        // 5. ExportReturn
        var ret = await _returns.CreateAsync(new CreateExportReturnDto(
            "", "20/12/2026", exp.Id,
            [new ExportReturnItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 1m, "Cây")],
            "draft", null, "HT", "DA-TRACE-01"));

        // 6. Stocktake
        var stRes = await _stocktakes.Create(new CreateStocktakeDto(
            null, "20/12/2026", null, "pending", "DA-TRACE-01", "Dự án Truy vết Người lập",
            "counting", false, "KK",
            [new StocktakeItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 0m, 97m, 0m)]), default);
        var st = Assert.IsType<StocktakeDto>(Assert.IsType<OkObjectResult>(stRes.Result).Value);

        // 7. Defects (FromPo + FromStock)
        var poItem = await _db.PurchaseOrderItems.FirstAsync(i => i.PoCode == "PO-ACT-01");
        var defectPo = await _defects.CreateFromPoAsync("PO-ACT-01", new CreateDefectFromPoRequest(
            [new CreateDefectFromPoLineRequest(poItem.Id, 1m, "Gỉ sét")], "Cong vênh", "Ghi nhận"));
        var defectStock = await _defects.CreateFromStockAsync(new CreateDefectFromStockRequest(
            "DA-TRACE-01", [new CreateDefectFromStockLineRequest("MAT-TRACE-01", 1m, "Móp méo")], "Hư hỏng kho"));

        // 8. PurchaseContract
        var contract = await _contracts.CreateAsync(new CreatePurchaseContractRequest(
            "HD-ACT-01", "Hợp đồng Audit", "PO-ACT-01", "DA-TRACE-01", 1,
            PurchaseContractStatuses.Draft, null, null, null, 10_000_000m, null));

        // 9. PurchaseEstimate
        var estimate = await _estimates.CreateAsync(new CreatePurchaseEstimateRequest(
            "DA-TRACE-01", "Dự toán Audit",
            [new PurchaseEstimateLineInput("MAT-TRACE-01", 5m, 900_000m)]));

        var events = await _db.ActivityEvents.AsNoTracking().ToListAsync();

        Assert.Contains(events, e =>
            e.Module == ActivityModules.Wms && e.Action == ActivityActions.ImportCreated
            && e.EntityType == "warehouse_import" && e.EntityCode == standaloneImport.VoucherCode
            && e.ActorUserId == actorId && e.ActorName == "Đặng Hoàng Kiểm Tra");

        Assert.Contains(events, e =>
            e.Module == ActivityModules.Purchasing && e.Action == ActivityActions.ImportCreated
            && e.EntityType == "warehouse_import" && e.EntityCode == poImport.VoucherCode);

        Assert.Contains(events, e =>
            e.Module == ActivityModules.Wms && e.Action == ActivityActions.ExportCreated
            && e.EntityType == "warehouse_export" && e.EntityCode == exp.VoucherCode);

        Assert.Contains(events, e =>
            e.Module == ActivityModules.Wms && e.Action == ActivityActions.TransferCreated
            && e.EntityType == "warehouse_transfer" && e.EntityCode == tr.VoucherCode);

        Assert.Contains(events, e =>
            e.Module == ActivityModules.Wms && e.Action == ActivityActions.ReturnCreated
            && e.EntityType == "warehouse_return" && e.EntityCode == ret.VoucherCode);

        Assert.Contains(events, e =>
            e.Module == ActivityModules.Wms && e.Action == ActivityActions.StocktakeCreated
            && e.EntityType == "warehouse_stocktake" && e.EntityCode == st.VoucherCode);

        Assert.Contains(events, e =>
            e.Module == ActivityModules.Wms && e.Action == ActivityActions.DefectCreated
            && e.EntityType == "purchase_defect" && e.EntityCode == defectPo.TicketCode);

        Assert.Contains(events, e =>
            e.Module == ActivityModules.Wms && e.Action == ActivityActions.DefectCreated
            && e.EntityType == "purchase_defect" && e.EntityCode == defectStock.TicketCode);

        Assert.Contains(events, e =>
            e.Module == ActivityModules.Purchasing && e.Action == ActivityActions.ContractCreated
            && e.EntityType == "purchase_contract" && e.EntityCode == contract.Code);

        Assert.Contains(events, e =>
            e.Module == ActivityModules.Purchasing && e.Action == ActivityActions.EstimateCreated
            && e.EntityType == "purchase_estimate" && e.EntityCode == estimate.Code);

        var history = await _notifications.GetHistoryAsync(
            ["wms.imports.view:all", "purchasing.orders.view", "purchasing.contracts.view"], limit: 50);

        Assert.Contains(history.Items, h => h.Kind == "import" && h.VoucherCode == standaloneImport.VoucherCode && h.Title == "Tạo phiếu nhập kho" && h.Route == "/warehouse/import");
        Assert.Contains(history.Items, h => h.Kind == "export" && h.VoucherCode == exp.VoucherCode && h.Title == "Tạo phiếu xuất kho" && h.Route == "/warehouse/export");
        Assert.Contains(history.Items, h => h.Kind == "transfer" && h.VoucherCode == tr.VoucherCode && h.Title == "Tạo phiếu chuyển kho" && h.Route == "/warehouse/transfer");
        Assert.Contains(history.Items, h => h.Kind == "return" && h.VoucherCode == ret.VoucherCode && h.Title == "Tạo phiếu hoàn trả" && h.Route == "/warehouse/returns");
        Assert.Contains(history.Items, h => h.Kind == "stocktake" && h.VoucherCode == st.VoucherCode && h.Title == "Tạo phiếu kiểm kê" && h.Route == "/stocktake/list");
        Assert.Contains(history.Items, h => h.Kind == "defect" && h.VoucherCode == defectPo.TicketCode && h.Title == "Tạo phiếu hàng lỗi" && h.Route == "/warehouse/defects");
        Assert.Contains(history.Items, h => h.Kind == "contract" && h.VoucherCode == contract.Code && h.Title == "Tạo hợp đồng mua hàng" && h.Route == "/purchasing/contracts");
        Assert.Contains(history.Items, h => h.Kind == "estimate" && h.VoucherCode == estimate.Code && h.Title == "Tạo dự toán mua hàng");
    }

    // ---------- Criterion 5: Accounting XNT Detail Report & Price Masking ----------

    [Fact]
    public async Task Criterion5_ProjectXntDetail_AndAccountingSheet3_IncludeCreatedByAndApprovedBy()
    {
        var approvedAt = new DateTime(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-XNT-TRACE",
            TransactionType = TransactionType.Import,
            ProjectCode = "DA-TRACE-01",
            BeneficiaryProjectCode = "DA-TRACE-01",
            IsDirectProcurement = true,
            SupplierName = "Công ty Cổ phần Thép Hòa Phát",
            InvoiceNumber = "HD-XNT-99",
            CreatedByName = "Nguyễn Văn Lập",
            ApprovedByName = "Trần Thị Duyệt",
            ApprovalStatus = ApprovalStatus.Approved,
            ApprovedAt = approvedAt,
            CreatedAt = approvedAt,
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-XNT-TRACE",
                    MaterialCode = "MAT-TRACE-01",
                    Quantity = 4m,
                    UnitPrice = 500_000m,
                }
            ]
        });
        await _db.SaveChangesAsync();

        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 31);

        var detail = await _reports.GetProjectXntDetailAsync(from, to, "DA-TRACE-01", null);
        var row = Assert.Single(detail, r => r.TicketCode == "NK-XNT-TRACE");
        Assert.Equal("Nguyễn Văn Lập", row.CreatedBy);
        Assert.Equal("Trần Thị Duyệt", row.ApprovedBy);

        // Price masking preserves CreatedBy & ApprovedBy
        var controller = new WmsReportsController(_reports)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([], "Test"))
                }
            }
        };
        var maskedRes = Assert.IsType<OkObjectResult>(
            (await controller.ProjectDetail(from, to, "DA-TRACE-01", null, CancellationToken.None)).Result);
        var maskedRows = Assert.IsAssignableFrom<IReadOnlyList<WmsProjectXntDetailRowDto>>(maskedRes.Value);
        var maskedRow = Assert.Single(maskedRows, r => r.TicketCode == "NK-XNT-TRACE");
        Assert.Equal(0m, maskedRow.ImportAmount);
        Assert.Equal("Nguyễn Văn Lập", maskedRow.CreatedBy);
        Assert.Equal("Trần Thị Duyệt", maskedRow.ApprovedBy);

        var summary = await _reports.GetAccountingSummaryAsync(from, to);
        var projSummary = await _reports.GetProjectXntSummaryAsync(from, to, "DA-TRACE-01", null);

        foreach (var includeValues in new[] { true, false })
        {
            var bytes = _reports.BuildAccountingWorkbook(summary, projSummary, detail, includeValues);
            using var wb = new XLWorkbook(new MemoryStream(bytes));
            var s3 = wb.Worksheet("CHI TIẾT XUẤT NHẬP TỒN DỰ ÁN");
            var headers = s3.Row(1).CellsUsed().Select(c => c.GetString()).ToList();

            var createdIdx = headers.IndexOf("Người lập") + 1;
            var approvedIdx = headers.IndexOf("Người duyệt") + 1;
            Assert.True(createdIdx > 0);
            Assert.True(approvedIdx > 0);
            Assert.Equal("Nguyễn Văn Lập", s3.Cell(2, createdIdx).GetString());
            Assert.Equal("Trần Thị Duyệt", s3.Cell(2, approvedIdx).GetString());
        }
    }

    // ---------- Criterion 6: Voucher Excel Exports & Signature Block ----------

    [Fact]
    public void Criterion6_VoucherExcelExports_PreserveMisaColumns_AndAddCreatorApproverSignatures()
    {
        var imports = new List<ImportDto>
        {
            new(
                "imp-1", "NK-0001", "20/12/2026", "NCC Hòa Phát", "PO-001", 2_000_000m,
                "approved", "approved", "Thủ kho Duyệt", "2026-12-20T10:00:00Z", "Thủ kho",
                [new ImportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 2m, "Cây", 1_000_000m)],
                "Người Lập NK", "Note", WmsWarehouseIds.General, false, "DA-TRACE-01", "2026-12-20T08:00:00Z")
        };

        using (var wbWithPrices = new XLWorkbook(new MemoryStream(_excel.BuildImportWorkbook(imports, includePrices: true))))
        {
            var headers = wbWithPrices.Worksheet("File nhập kho misa").Row(1).CellsUsed().Select(c => c.GetString()).ToList();
            Assert.Equal(11, headers.Count);
        }
        using (var wbNoPrices = new XLWorkbook(new MemoryStream(_excel.BuildImportWorkbook(imports, includePrices: false))))
        {
            var headers = wbNoPrices.Worksheet("File nhập kho misa").Row(1).CellsUsed().Select(c => c.GetString()).ToList();
            Assert.Equal(9, headers.Count);
        }

        var exportDto = new ExportDto(
            "exp-1", "XK-0001", "20/12/2026", "SO-01", "Công trình A", "", "Dự án A",
            [new ExportItemDto("MAT-TRACE-01", "MAT-TRACE-01", "Ống thép đúc DN100", 3m, "Cây", "Giao gấp")],
            "approved", "Nguyễn Văn Lập XK", "Xuất công trình", "Trần Thị Duyệt XK", "2026-12-20T11:00:00Z",
            "DA-TRACE-01", "Dự án Truy vết Người lập", "2026-12-20T09:00:00Z");

        using (var wbExp = new XLWorkbook(new MemoryStream(_excel.BuildExportWorkbook([exportDto]))))
        {
            var ws = wbExp.Worksheet("Phieu xuat");
            var headers = ws.Row(1).CellsUsed().Select(c => c.GetString()).ToList();
            var creatorCol = headers.IndexOf("Người tạo") + 1;
            var approverCol = headers.IndexOf("Người duyệt") + 1;
            Assert.True(creatorCol > 0);
            Assert.Equal(creatorCol + 1, approverCol);
            Assert.Equal("Nguyễn Văn Lập XK", ws.Cell(2, creatorCol).GetString());
            Assert.Equal("Trần Thị Duyệt XK", ws.Cell(2, approverCol).GetString());
        }

        using (var wbSingle = new XLWorkbook(new MemoryStream(_excel.BuildSingleExportWorkbook(exportDto))))
        {
            var ws = wbSingle.Worksheet("Phieu xuat kho");
            var creatorMetaRow = ws.RowsUsed().First(r => r.Cell(1).GetString() == "Người lập").RowNumber();
            Assert.Equal("Nguyễn Văn Lập XK", ws.Cell(creatorMetaRow, 2).GetString());
            Assert.Equal("Người duyệt", ws.Cell(creatorMetaRow + 1, 1).GetString());
            Assert.Equal("Trần Thị Duyệt XK", ws.Cell(creatorMetaRow + 1, 2).GetString());

            var sigRow = ws.RowsUsed().First(r => r.Cell(1).GetString() == "Người lập phiếu").RowNumber();
            Assert.Equal("Thủ kho (xuất/nhận) / Chỉ huy công trình", ws.Cell(sigRow, 3).GetString());
            Assert.Equal("Trưởng bộ phận", ws.Cell(sigRow, 5).GetString());

            foreach (var col in new[] { 1, 3, 5 })
            {
                Assert.Equal("(Ký, ghi rõ họ tên)", ws.Cell(sigRow + 1, col).GetString());
                Assert.True(ws.Cell(sigRow + 1, col).Style.Font.Italic);
                Assert.Equal(XLAlignmentHorizontalValues.Center, ws.Cell(sigRow + 1, col).Style.Alignment.Horizontal);
            }

            Assert.Equal("Nguyễn Văn Lập XK", ws.Cell(sigRow + 4, 1).GetString());
            Assert.True(ws.Cell(sigRow + 4, 1).Style.Font.Bold);
            Assert.Equal(XLAlignmentHorizontalValues.Center, ws.Cell(sigRow + 4, 1).Style.Alignment.Horizontal);
            Assert.Contains(ws.MergedRanges, r =>
                r.RangeAddress.FirstAddress.RowNumber == sigRow + 4
                && r.RangeAddress.FirstAddress.ColumnNumber == 1
                && r.RangeAddress.LastAddress.ColumnNumber == 2);
        }

        var transferDto = new TransferDto(
            "tr-1", "KC-0001", "20/12/2026", WmsWarehouseIds.Factory, "Kho vật tư phụ",
            "DA-TRACE-01", "Dự án A", [], "approved",
            "Nguyễn Văn Lập CK", "Chuyển kho", "Trần Thị Duyệt CK", "2026-12-20T12:00:00Z",
            null, null, "DA-TRACE-01", "Dự án A", "2026-12-20T09:00:00Z");

        using (var wbTr = new XLWorkbook(new MemoryStream(_excel.BuildTransferWorkbook([transferDto]))))
        {
            var ws = wbTr.Worksheet("Phieu chuyen");
            var headers = ws.Row(1).CellsUsed().Select(c => c.GetString()).ToList();
            var creatorCol = headers.IndexOf("Người tạo") + 1;
            var approverCol = headers.IndexOf("Người duyệt") + 1;
            Assert.True(creatorCol > 0);
            Assert.Equal(creatorCol + 1, approverCol);
            Assert.Equal("Nguyễn Văn Lập CK", ws.Cell(2, creatorCol).GetString());
            Assert.Equal("Trần Thị Duyệt CK", ws.Cell(2, approverCol).GetString());
        }
    }

    private sealed class MutableUser : ICurrentUser
    {
        public Guid Id { get; private set; } = Guid.NewGuid();
        public string Email { get; private set; } = "user@mayzer.vn";
        public string Name { get; private set; } = "User";
        public string EmployeeCode => "NV-TRACE";
        public int? EmployeeId => null;
        public IReadOnlyList<string> Roles { get; private set; } = [RolePermissionTemplates.AdminRole];
        public IReadOnlyList<string> Permissions { get; private set; } = [.. PermissionCatalog.All];
        public bool IsAuthenticated { get; private set; } = true;

        public void SetAuthenticated(Guid id, string name, string email)
        {
            Id = id;
            Name = name;
            Email = email;
            IsAuthenticated = true;
        }

        public void SetUnauthenticated(string name = "")
        {
            Id = Guid.Empty;
            Name = name;
            Email = string.Empty;
            IsAuthenticated = false;
        }

        public bool IsInRole(string role) => Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
        public bool HasPermission(string permission) =>
            IsInRole(RolePermissionTemplates.AdminRole) || Permissions.Contains(permission);
    }

    private sealed class NoOpActivityHubContext : IHubContext<ActivityHub>
    {
        public IHubClients Clients { get; } = new NoOpHubClients();
        public IGroupManager Groups => throw new NotImplementedException();

        private sealed class NoOpHubClients : IHubClients
        {
            private static readonly IClientProxy Proxy = new NoOpClientProxy();
            public IClientProxy All => Proxy;
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => Proxy;
            public IClientProxy Client(string connectionId) => Proxy;
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => Proxy;
            public IClientProxy Group(string groupName) => Proxy;
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Proxy;
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => Proxy;
            public IClientProxy User(string userId) => Proxy;
            public IClientProxy Users(IReadOnlyList<string> userIds) => Proxy;
        }

        private sealed class NoOpClientProxy : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) =>
                Task.CompletedTask;
        }
    }
}
