using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public sealed class PurchaseOrderInstallmentDocumentCleanupTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new();
    private readonly PurchaseOrderService _orders;

    public PurchaseOrderInstallmentDocumentCleanupTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"po-inst-doc-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);

        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-DOC-01",
            ProjectName = "Dự án Chứng từ",
            PmName = "PM",
            StartDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = ProjectStatus.Active,
        });
        _db.Suppliers.Add(new Supplier
        {
            Id = 1,
            SupplierCode = "NCC-DOC",
            SupplierName = "NCC Chứng từ",
        });
        _db.SaveChanges();

        var plans = new PurchasePlanService(
            _db, new PurchasePlanCodeGenerator(_db), _user, new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(), new UpdatePurchasePlanRequestValidator());
        _orders = new PurchaseOrderService(
            _db, new PurchaseOrderCodeGenerator(_db), plans, _user, new FakeActivityEventWriter(),
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(), new UpdatePurchaseOrderRequestValidator());
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Fact]
    public async Task DeleteInstallmentDocumentAsync_RemovesOrphanPurchaseOrderAttachment_AndPreservesSharedOrUnrelated()
    {
        var po = new PurchaseOrder
        {
            Code = "PO-DOC-CLEAN-1",
            ProjectCode = "DA-DOC-01",
            SupplierId = 1,
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            OrderDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Installments =
            [
                new PurchaseOrderInstallment
                {
                    PoCode = "PO-DOC-CLEAN-1",
                    StageNumber = 1,
                    Percent = 50m,
                    Status = PurchaseOrderInstallmentStatuses.Open,
                    RequiredDocTypes = "[\"CO\",\"CQ\"]",
                },
                new PurchaseOrderInstallment
                {
                    PoCode = "PO-DOC-CLEAN-1",
                    StageNumber = 2,
                    Percent = 50m,
                    Status = PurchaseOrderInstallmentStatuses.Open,
                    RequiredDocTypes = "[\"CO\"]",
                },
            ],
        };
        _db.PurchaseOrders.Add(po);
        _db.PurchaseOrderAttachments.Add(new PurchaseOrderAttachment
        {
            PoCode = po.Code,
            DocType = PurchaseOrderAttachmentDocTypes.Other,
            FileName = "unrelated.pdf",
            StorageKey = "purchasing/orders/PO-DOC-CLEAN-1/unrelated.pdf",
            UploadedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        await using var stream1 = new MemoryStream([0x25, 0x50, 0x44, 0x46]);
        var uploaded = await _orders.UploadInstallmentDocumentAsync(
            po.Code, 1, "CO", "co-doc.pdf", "application/pdf", stream1, CancellationToken.None);
        Assert.NotNull(uploaded);

        Assert.True(await _db.PurchaseOrderAttachments.AnyAsync(a =>
            a.PoCode == po.Code && a.StorageKey == uploaded!.StoragePath));

        // Add a shared StoragePath reference in stage 2 + another separate doc in stage 1
        await using var stream2 = new MemoryStream([0x25, 0x50, 0x44, 0x46]);
        var sharedDoc = await _orders.UploadInstallmentDocumentAsync(
            po.Code, 1, "CQ", "cq-shared.pdf", "application/pdf", stream2, CancellationToken.None);
        var stage2 = await _db.PurchaseOrderInstallments.FirstAsync(i => i.PoCode == po.Code && i.StageNumber == 2);
        _db.PurchaseOrderInstallmentDocuments.Add(new PurchaseOrderInstallmentDocument
        {
            InstallmentId = stage2.Id,
            DocType = "CO",
            FileName = "cq-shared.pdf",
            ContentType = "application/pdf",
            StoragePath = sharedDoc!.StoragePath,
            UploadedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        // Deleting CO removes its matching PurchaseOrderAttachment, keeps unrelated attachment
        Assert.True(await _orders.DeleteInstallmentDocumentAsync(po.Code, 1, uploaded!.Id, CancellationToken.None));
        Assert.False(await _db.PurchaseOrderAttachments.AnyAsync(a =>
            a.PoCode == po.Code && a.StorageKey == uploaded.StoragePath));
        Assert.True(await _db.PurchaseOrderAttachments.AnyAsync(a =>
            a.PoCode == po.Code && a.StorageKey == "purchasing/orders/PO-DOC-CLEAN-1/unrelated.pdf"));

        // Deleting stage 1 CQ keeps the shared PurchaseOrderAttachment because stage 2 still references StoragePath
        Assert.True(await _orders.DeleteInstallmentDocumentAsync(po.Code, 1, sharedDoc.Id, CancellationToken.None));
        Assert.True(await _db.PurchaseOrderAttachments.AnyAsync(a =>
            a.PoCode == po.Code && a.StorageKey == sharedDoc.StoragePath));
    }
}
