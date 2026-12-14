using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

namespace NamViet.ERP.Tests.Purchasing;

public sealed class PurchaseDocumentServiceTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly PurchaseDocumentService _service;

    public PurchaseDocumentServiceTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"purchase-docs-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _service = new PurchaseDocumentService(_db);
    }

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Fact]
    public async Task ListAsync_FiltersPoCode_ByExactAndCaseInsensitivePartialMatch()
    {
        _db.PurchaseOrders.AddRange(
            new PurchaseOrder
            {
                Code = "PO-2026-041",
                PlanCode = "KHMH-2026-001",
                ProjectCode = "26-WOOFUNG-CN",
                SupplierId = 1,
                SupplierNameSnapshot = "Công ty Cổ phần Thép Hòa Phát",
                OrderDate = new DateOnly(2026, 11, 10),
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                Attachments =
                [
                    new PurchaseOrderAttachment
                    {
                        Id = Guid.NewGuid(),
                        PoCode = "PO-2026-041",
                        DocType = "bbgh",
                        FileName = "bbgh-thep-i300.jpg",
                        StorageKey = "po/PO-2026-041/bbgh-thep-i300.jpg",
                        UploadedAt = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc),
                        UploadedByName = "Nguyễn Văn Hoàng",
                    }
                ],
            },
            new PurchaseOrder
            {
                Code = "PO-2026-099",
                PlanCode = "KHMH-2026-002",
                ProjectCode = "26-WOOFUNG-CN",
                SupplierId = 2,
                SupplierNameSnapshot = "Công ty TNHH Ống Thép Việt Đức",
                OrderDate = new DateOnly(2026, 11, 15),
                ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
                Attachments =
                [
                    new PurchaseOrderAttachment
                    {
                        Id = Guid.NewGuid(),
                        PoCode = "PO-2026-099",
                        DocType = "co",
                        FileName = "co-ong-thep.pdf",
                        StorageKey = "po/PO-2026-099/co-ong-thep.pdf",
                        UploadedAt = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc),
                        UploadedByName = "Nguyễn Văn Hoàng",
                    }
                ],
            });
        await _db.SaveChangesAsync();

        var exact = await _service.ListAsync(1, 20, "PO-2026-041", null, null, null, null);
        Assert.Single(exact.Items);
        Assert.Equal("PO-2026-041", exact.Items[0].PoCode);

        var partialLower = await _service.ListAsync(1, 20, "po-2026-09", null, null, null, null);
        Assert.Single(partialLower.Items);
        Assert.Equal("PO-2026-099", partialLower.Items[0].PoCode);

        var partialShared = await _service.ListAsync(1, 20, "2026", null, null, null, null);
        Assert.Equal(2, partialShared.TotalCount);
    }
}
