using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public sealed class PurchasePaymentDocTypeTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly PurchasePaymentDocTypeService _service;
    private readonly PurchaseSettingsDocTypesController _controller;

    public PurchasePaymentDocTypeTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"doc-types-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _db.Database.EnsureCreated();
        _service = new PurchasePaymentDocTypeService(_db);
        _controller = new PurchaseSettingsDocTypesController(_service);
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Fact]
    public async Task ListAsync_SeedsEightBuiltInDocTypes_OrderedBySortOrder()
    {
        var items = await _service.ListAsync();

        Assert.Equal(8, items.Count);
        Assert.Equal(
            ["CO", "CQ", "DNTT", "CONTRACT", "INVOICE", "BBNT", "BBGH", "OTHER"],
            items.Select(i => i.Code).ToArray());
        Assert.All(items, i =>
        {
            Assert.True(i.IsSystem);
            Assert.True(i.IsActive);
        });
    }

    [Fact]
    public async Task ListAsync_WithoutEnsureCreated_AutoSeedsDefaultsIdempotently()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"doc-types-noseed-{Guid.NewGuid():N}")
            .Options;
        await using var freshDb = new WarehouseDbContext(options);
        var svc = new PurchasePaymentDocTypeService(freshDb);

        var first = await svc.ListAsync();
        var second = await svc.ListAsync();

        Assert.Equal(8, first.Count);
        Assert.Equal(8, second.Count);
    }

    [Fact]
    public async Task ListAsync_SupportsVietnameseSearchAndActiveOnlyFilter()
    {
        await _service.CreateAsync(new CreatePurchasePaymentDocTypeRequest(
            Code: "BLTU",
            Name: "Bảo lãnh tạm ứng",
            Description: "Thư bảo lãnh ngân hàng cho đợt tạm ứng",
            IsActive: false));

        var bbItems = await _service.ListAsync(search: "bien ban");
        Assert.Equal(2, bbItems.Count);
        Assert.Contains(bbItems, x => x.Code == "BBNT");
        Assert.Contains(bbItems, x => x.Code == "BBGH");

        var descItems = await _service.ListAsync(search: "xuat xu");
        Assert.Single(descItems);
        Assert.Equal("CO", descItems[0].Code);

        var activeOnly = await _service.ListAsync(activeOnly: true);
        Assert.DoesNotContain(activeOnly, x => x.Code == "BLTU");
    }

    [Fact]
    public async Task CreateAsync_GeneratesNormalizedCodeAndSortOrder_AndRejectsDuplicates()
    {
        var autoCoded = await _service.CreateAsync(new CreatePurchasePaymentDocTypeRequest(
            Code: null,
            Name: "Giấy bảo lãnh tạm ứng",
            Description: "Phát hành bởi ngân hàng"));

        Assert.Equal("GIAY_BAO_LANH_TAM_UNG", autoCoded.Code);
        Assert.Equal(9, autoCoded.SortOrder);
        Assert.False(autoCoded.IsSystem);
        Assert.True(autoCoded.IsActive);

        var explicitCoded = await _service.CreateAsync(new CreatePurchasePaymentDocTypeRequest(
            Code: "  giay_bao_hanh ",
            Name: "Giấy bảo hành thiết bị"));

        Assert.Equal("GIAY_BAO_HANH", explicitCoded.Code);
        Assert.Equal(10, explicitCoded.SortOrder);

        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _service.CreateAsync(new CreatePurchasePaymentDocTypeRequest(
                Code: "giay_bao_hanh",
                Name: "Trùng mã")));

        var conflictResult = await _controller.Create(new CreatePurchasePaymentDocTypeRequest(
            Code: "CO",
            Name: "Trùng CO"));
        Assert.IsType<ConflictObjectResult>(conflictResult.Result);

        var badResult = await _controller.Create(new CreatePurchasePaymentDocTypeRequest(
            Code: "BAD",
            Name: "   "));
        Assert.IsType<BadRequestObjectResult>(badResult.Result);
    }

    [Fact]
    public async Task UpdateAsync_AllowsRenamingReorderingAndDeactivatingSystemDocType()
    {
        var co = (await _service.ListAsync()).First(d => d.Code == "CO");
        var previousUpdatedAt = co.UpdatedAt;

        var updated = await _service.UpdateAsync(co.Id, new UpdatePurchasePaymentDocTypeRequest(
            Name: "C/O (Xuất xứ)",
            Description: "Bắt buộc cho hàng nhập khẩu",
            SortOrder: 99,
            IsActive: false));

        Assert.NotNull(updated);
        Assert.Equal("CO", updated.Code);
        Assert.Equal("C/O (Xuất xứ)", updated.Name);
        Assert.Equal("Bắt buộc cho hàng nhập khẩu", updated.Description);
        Assert.Equal(99, updated.SortOrder);
        Assert.False(updated.IsActive);
        Assert.True(updated.IsSystem);
        Assert.True(updated.UpdatedAt >= previousUpdatedAt);

        var missing = await _controller.Update(9999, new UpdatePurchasePaymentDocTypeRequest("Không tồn tại"));
        Assert.IsType<NotFoundObjectResult>(missing.Result);
    }

    [Fact]
    public async Task DeleteAsync_BlocksSystemAndReferencedDocTypes_AndDeletesUnusedCustomDocType()
    {
        var systemItem = (await _service.ListAsync()).First(d => d.Code == "INVOICE");
        var systemDelete = await _controller.Delete(systemItem.Id);
        var systemConflict = Assert.IsType<ConflictObjectResult>(systemDelete);
        Assert.Contains("Ngừng dùng", systemConflict.Value?.ToString() ?? string.Empty);

        var customReqRef = await _service.CreateAsync(new CreatePurchasePaymentDocTypeRequest("BLTU", "Bảo lãnh tạm ứng"));
        var customDocRef = await _service.CreateAsync(new CreatePurchasePaymentDocTypeRequest("GIAY_BAO_HANH", "Giấy bảo hành"));
        var customUnused = await _service.CreateAsync(new CreatePurchasePaymentDocTypeRequest("TAM_UNG_KHAC", "Tạm ứng khác"));

        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-DOC-REF",
            PlanCode = "KHMH-DOC-REF",
            OrderDate = new DateOnly(2026, 12, 1),
            ApprovalStatus = PurchaseOrderApprovalStatuses.Draft,
            Installments =
            [
                new PurchaseOrderInstallment
                {
                    PoCode = "PO-DOC-REF",
                    StageNumber = 1,
                    Percent = 100m,
                    Status = PurchaseOrderInstallmentStatuses.Open,
                    RequiredDocTypes = "[\"BLTU\"]",
                    Documents =
                    [
                        new PurchaseOrderInstallmentDocument
                        {
                            DocType = "GIAY_BAO_HANH",
                            FileName = "bh.pdf",
                            ContentType = "application/pdf",
                            StoragePath = "test/bh.pdf",
                        }
                    ]
                }
            ]
        });
        await _db.SaveChangesAsync();

        var reqRefConflict = await _controller.Delete(customReqRef.Id);
        Assert.IsType<ConflictObjectResult>(reqRefConflict);

        var docRefConflict = await _controller.Delete(customDocRef.Id);
        Assert.IsType<ConflictObjectResult>(docRefConflict);

        var okDelete = await _controller.Delete(customUnused.Id);
        Assert.IsType<NoContentResult>(okDelete);
        Assert.Null(await _service.GetByIdAsync(customUnused.Id));
    }

    [Fact]
    public async Task CustomDocTypes_WorkAcrossPoCreationUploadCompleteAndMissingDocCalculation()
    {
        await _service.CreateAsync(new CreatePurchasePaymentDocTypeRequest("BLTU", "Bảo lãnh tạm ứng"));
        await _service.CreateAsync(new CreatePurchasePaymentDocTypeRequest("GIAY_BAO_HANH", "Giấy bảo hành"));

        var user = new FakeCurrentUser();
        var plans = new PurchasePlanService(
            _db, new PurchasePlanCodeGenerator(_db), user, new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(), new UpdatePurchasePlanRequestValidator());
        var orders = new PurchaseOrderService(
            _db, new PurchaseOrderCodeGenerator(_db), plans, user, new FakeActivityEventWriter(),
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(), new UpdatePurchaseOrderRequestValidator());
        var payments = new PurchasePaymentService(
            _db, new PurchasePaymentCodeGenerator(_db), user, new FakeActivityEventWriter(),
            new CreatePurchasePaymentRequestValidator());

        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-DOC",
            ProjectName = "Dự án chứng từ",
            PmName = "PM",
            StartDate = new DateOnly(2026, 12, 1),
            Status = ProjectStatus.Active,
        });
        _db.Suppliers.Add(new Supplier
        {
            Id = 101,
            SupplierCode = "NCC-DOC",
            SupplierName = "NCC Chứng từ",
            MaxDebtDays = 30,
            ApprovalStatus = SupplierApprovalStatuses.Approved,
        });
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-DOC",
            MaterialName = "Cáp điện",
            CategoryId = 1,
            Unit = "Mét",
            IsActive = true,
        });
        await _db.SaveChangesAsync();

        var createdPlan = await plans.CreateAsync(new CreatePurchasePlanRequest("DA-DOC", "test"));
        var plan = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == createdPlan.Code);
        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 1,
            MaterialCode = "VT-DOC",
            ProductName = "Cáp điện",
            Unit = "Mét",
            Quantity = 10,
            ProposalSupplierName = "NCC Chứng từ",
            SelectedSupplierName = "NCC Chứng từ",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 50_000,
            BudgetAmount = 500_000,
        });
        plans.RecalcTotals(plan);
        await _db.SaveChangesAsync();
        await plans.SubmitAsync(plan.Code);
        await plans.ApproveL1Async(plan.Code);
        await plans.ApproveL2Async(plan.Code);

        var po = await orders.CreateAsync(new CreatePurchaseOrderRequest(
            PlanCode: plan.Code,
            SupplierId: 101,
            OrderDate: null,
            Note: null,
            Lines: [new CreatePurchaseOrderLineRequest(plan.Lines.First().Id, 10, 50_000, null, null)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["bltu", "GIAY_BAO_HANH"])]));

        Assert.Equal(["BLTU", "GIAY_BAO_HANH"], po.Installments.Single().RequiredDocTypes);

        await orders.ApproveAsync(po.Code);

        var beforeUpload = await payments.GetNextStageAsync(po.Code);
        Assert.NotNull(beforeUpload);
        Assert.Equal(["BLTU", "GIAY_BAO_HANH"], beforeUpload.MissingDocTypes);

        using var ms1 = new MemoryStream(Encoding.UTF8.GetBytes("pdf-1"));
        await orders.UploadInstallmentDocumentAsync(po.Code, 1, "BLTU", "bltu.pdf", "application/pdf", ms1);

        var afterFirstUpload = await payments.GetNextStageAsync(po.Code);
        Assert.NotNull(afterFirstUpload);
        Assert.Equal(["GIAY_BAO_HANH"], afterFirstUpload.MissingDocTypes);

        await Assert.ThrowsAsync<PurchasingConflictException>(() => orders.CompleteInstallmentAsync(po.Code, 1));

        using var ms2 = new MemoryStream(Encoding.UTF8.GetBytes("pdf-2"));
        await orders.UploadInstallmentDocumentAsync(po.Code, 1, "giay_bao_hanh", "bh.pdf", "application/pdf", ms2);

        var afterAllUploads = await payments.GetNextStageAsync(po.Code);
        Assert.NotNull(afterAllUploads);
        Assert.Empty(afterAllUploads.MissingDocTypes);

        var completed = await orders.CompleteInstallmentAsync(po.Code, 1);
        Assert.NotNull(completed);
        Assert.Equal(PurchaseOrderInstallmentStatuses.Completed, completed.Status);
    }

    [Fact]
    public async Task UploadInstallmentDocumentAsync_AcceptsJpgAndPngImagesForBbgh_AndPersistsMetadata()
    {
        var user = new FakeCurrentUser();
        var plans = new PurchasePlanService(
            _db, new PurchasePlanCodeGenerator(_db), user, new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(), new UpdatePurchasePlanRequestValidator());
        var orders = new PurchaseOrderService(
            _db, new PurchaseOrderCodeGenerator(_db), plans, user, new FakeActivityEventWriter(),
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(), new UpdatePurchaseOrderRequestValidator());

        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-BBGH-IMG",
            ProjectName = "Dự án ảnh BBGH",
            PmName = "PM",
            StartDate = new DateOnly(2026, 12, 1),
            Status = ProjectStatus.Active,
        });
        _db.Suppliers.Add(new Supplier
        {
            Id = 202,
            SupplierCode = "NCC-BBGH",
            SupplierName = "NCC Giao hàng",
            MaxDebtDays = 30,
            ApprovalStatus = SupplierApprovalStatuses.Approved,
        });
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-BBGH",
            MaterialName = "Ống thép D114",
            CategoryId = 1,
            Unit = "Cây",
            IsActive = true,
        });
        await _db.SaveChangesAsync();

        var createdPlan = await plans.CreateAsync(new CreatePurchasePlanRequest("DA-BBGH-IMG", "test bbgh image"));
        var plan = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == createdPlan.Code);
        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 1,
            MaterialCode = "VT-BBGH",
            ProductName = "Ống thép D114",
            Unit = "Cây",
            Quantity = 20,
            ProposalSupplierName = "NCC Giao hàng",
            SelectedSupplierName = "NCC Giao hàng",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 200_000,
            BudgetAmount = 4_000_000,
        });
        plans.RecalcTotals(plan);
        await _db.SaveChangesAsync();
        await plans.SubmitAsync(plan.Code);
        await plans.ApproveL1Async(plan.Code);
        await plans.ApproveL2Async(plan.Code);

        var po = await orders.CreateAsync(new CreatePurchaseOrderRequest(
            PlanCode: plan.Code,
            SupplierId: 202,
            OrderDate: null,
            Note: null,
            Lines: [new CreatePurchaseOrderLineRequest(plan.Lines.First().Id, 20, 200_000, null, null)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["BBGH"])]));

        await orders.ApproveAsync(po.Code);

        using var jpgStream = new MemoryStream([0xFF, 0xD8, 0xFF, 0xE0]);
        var jpgDoc = await orders.UploadInstallmentDocumentAsync(
            po.Code, 1, "bbgh", "bbgh-mat-truoc.jpg", "image/jpeg", jpgStream);
        Assert.NotNull(jpgDoc);
        Assert.Equal("BBGH", jpgDoc.DocType);
        Assert.Equal("bbgh-mat-truoc.jpg", jpgDoc.FileName);
        Assert.Equal("image/jpeg", jpgDoc.ContentType);

        using var pngStream = new MemoryStream([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var pngDoc = await orders.UploadInstallmentDocumentAsync(
            po.Code, 1, "BBGH", "bbgh-ky-nhan.png", "image/png", pngStream);
        Assert.NotNull(pngDoc);
        Assert.Equal("BBGH", pngDoc.DocType);
        Assert.Equal("bbgh-ky-nhan.png", pngDoc.FileName);
        Assert.Equal("image/png", pngDoc.ContentType);

        var listed = await orders.ListInstallmentDocumentsAsync(po.Code, 1);
        Assert.NotNull(listed);
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, d => d.FileName == "bbgh-mat-truoc.jpg" && d.ContentType == "image/jpeg");
        Assert.Contains(listed, d => d.FileName == "bbgh-ky-nhan.png" && d.ContentType == "image/png");
    }

    [Fact]
    public async Task UploadInstallmentDocumentAsync_AutoSyncsToPurchaseOrderAttachments()
    {
        var user = new FakeCurrentUser();
        var plans = new PurchasePlanService(
            _db, new PurchasePlanCodeGenerator(_db), user, new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(), new UpdatePurchasePlanRequestValidator());
        var orders = new PurchaseOrderService(
            _db, new PurchaseOrderCodeGenerator(_db), plans, user, new FakeActivityEventWriter(),
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(), new UpdatePurchaseOrderRequestValidator());

        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-SYNC-ATT",
            ProjectName = "Dự án đồng bộ hồ sơ",
            PmName = "PM",
            StartDate = new DateOnly(2026, 12, 1),
            Status = ProjectStatus.Active,
        });
        _db.Suppliers.Add(new Supplier
        {
            Id = 203,
            SupplierCode = "NCC-SYNC",
            SupplierName = "NCC Đồng bộ",
            MaxDebtDays = 30,
            ApprovalStatus = SupplierApprovalStatuses.Approved,
        });
        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-SYNC",
            MaterialName = "Van công nghiệp DN100",
            CategoryId = 1,
            Unit = "Cái",
            IsActive = true,
        });
        await _db.SaveChangesAsync();

        var createdPlan = await plans.CreateAsync(new CreatePurchasePlanRequest("DA-SYNC-ATT", "sync test"));
        var plan = await _db.PurchasePlans.Include(p => p.Lines).FirstAsync(p => p.Code == createdPlan.Code);
        plan.Lines.Add(new PurchasePlanLine
        {
            PlanCode = plan.Code,
            LineNo = 1,
            MaterialCode = "VT-SYNC",
            ProductName = "Van công nghiệp DN100",
            Unit = "Cái",
            Quantity = 5,
            ProposalSupplierName = "NCC Đồng bộ",
            SelectedSupplierName = "NCC Đồng bộ",
            PurchaseStatus = PurchaseLineStatuses.NotPurchased,
            BudgetUnitPrice = 1_000_000,
            BudgetAmount = 5_000_000,
        });
        plans.RecalcTotals(plan);
        await _db.SaveChangesAsync();
        await plans.SubmitAsync(plan.Code);
        await plans.ApproveL1Async(plan.Code);
        await plans.ApproveL2Async(plan.Code);

        var po = await orders.CreateAsync(new CreatePurchaseOrderRequest(
            PlanCode: plan.Code,
            SupplierId: 203,
            OrderDate: null,
            Note: null,
            Lines: [new CreatePurchaseOrderLineRequest(plan.Lines.First().Id, 5, 1_000_000, null, null)],
            Installments: [new PurchaseOrderInstallmentRequest(1, 100m, ["CO", "BBGH"])]));

        await orders.ApproveAsync(po.Code);

        using var coStream = new MemoryStream(Encoding.UTF8.GetBytes("%PDF-1.4 co"));
        var coDoc = await orders.UploadInstallmentDocumentAsync(
            po.Code, 1, "CO", "co-van-dn100.pdf", "application/pdf", coStream);
        Assert.NotNull(coDoc);

        using var bbghStream = new MemoryStream([0xFF, 0xD8, 0xFF, 0xE0]);
        var bbghDoc = await orders.UploadInstallmentDocumentAsync(
            po.Code, 1, "BBGH", "bbgh-van-dn100.jpg", "image/jpeg", bbghStream);
        Assert.NotNull(bbghDoc);

        var attachments = await orders.ListAttachmentsAsync(po.Code);
        Assert.NotNull(attachments);
        Assert.Equal(2, attachments.Count);
        Assert.Contains(attachments, a =>
            a.DocType == PurchaseOrderAttachmentDocTypes.Co
            && a.FileName == "co-van-dn100.pdf"
            && a.StorageKey == coDoc.StoragePath);
        Assert.Contains(attachments, a =>
            a.DocType == PurchaseOrderAttachmentDocTypes.Bbgh
            && a.FileName == "bbgh-van-dn100.jpg"
            && a.StorageKey == bbghDoc.StoragePath);
    }

    [Fact]
    public void PermissionsAndControllerPolicies_AreCataloguedAndEnforced()
    {
        Assert.True(PermissionCatalog.IsValid("purchasing.settings.update"));
        Assert.Contains("purchasing.settings.update", RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.AdminRole));

        Assert.DoesNotContain("purchasing.settings.update", RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.ProcurementRole));
        Assert.DoesNotContain("purchasing.settings.update", RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.ProcurementLeadRole));
        Assert.DoesNotContain("purchasing.settings.update", RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.AccountantRole));
        Assert.DoesNotContain("purchasing.settings.update", RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.BodRole));
        Assert.DoesNotContain("purchasing.settings.update", RolePermissionTemplates.ForIdentityRole(RolePermissionTemplates.ProcurementBossRole));

        var controllerType = typeof(PurchaseSettingsDocTypesController);
        Assert.NotNull(controllerType.GetCustomAttribute<AuthorizeAttribute>());
        var route = controllerType.GetCustomAttribute<RouteAttribute>();
        Assert.Equal("api/purchasing/settings/doc-types", route?.Template);

        var actions = controllerType
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName);

        foreach (var action in actions)
        {
            Assert.Empty(action.GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true));
            if (action.Name is nameof(PurchaseSettingsDocTypesController.List)
                or nameof(PurchaseSettingsDocTypesController.GetById))
            {
                var anyAttr = action.GetCustomAttribute<RequireAnyPermissionAttribute>();
                Assert.NotNull(anyAttr);
            }
            else
            {
                var reqAttr = action.GetCustomAttribute<RequirePermissionAttribute>();
                Assert.NotNull(reqAttr);
                Assert.Equal("purchasing.settings.update", reqAttr.Permission);
                Assert.Null(action.GetCustomAttribute<RequireAnyPermissionAttribute>());
            }
        }
    }
}
