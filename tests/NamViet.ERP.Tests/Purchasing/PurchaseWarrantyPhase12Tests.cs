using System.Text;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Services.Storage;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Time;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public sealed class PurchaseWarrantyPhase12Tests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new();
    private readonly InMemoryFileStorage _storage = new();
    private readonly PurchaseWarrantyService _service;

    public PurchaseWarrantyPhase12Tests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"warranty-phase12-{Guid.NewGuid():N}")
            .Options;
        _db = new WarehouseDbContext(options);
        _service = new PurchaseWarrantyService(_db, _user, _storage);
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    private PurchaseWarranty SeedWarranty(
        string code,
        int poItemId,
        int supplierId,
        string supplierName,
        string materialName,
        decimal quantity,
        DateOnly? warrantyEndDate,
        string status = PurchaseWarrantyStatuses.Active)
    {
        var w = new PurchaseWarranty
        {
            Id = Guid.NewGuid(),
            Code = code,
            PoCode = $"PO-{code}",
            PoItemId = poItemId,
            ProjectCode = "DA-NV-01",
            SupplierId = supplierId,
            SupplierName = supplierName,
            MaterialCode = $"VT-{poItemId}",
            MaterialName = materialName,
            Unit = "Bộ",
            Quantity = quantity,
            WarrantyMonths = 12,
            AnchorType = PurchaseWarrantyAnchorTypes.Delivery,
            DeliveryDate = warrantyEndDate?.AddMonths(-12).AddDays(1),
            WarrantyEndDate = warrantyEndDate,
            Status = status,
        };
        _db.PurchaseWarranties.Add(w);
        return w;
    }

    [Fact]
    public async Task ListAsync_FiltersRealTimeExpiryStatus_AndComputesCountdownFields()
    {
        var today = VietnamClock.Today;
        // Stale DB status = "active", but WarrantyEndDate is in the past -> actually expired
        var staleExpired = SeedWarranty("BH-0001", 1, 10, "NCC Cơ Điện Miền Nam", "Bơm ly tâm Ebara 5HP", 2, today.AddDays(-5), PurchaseWarrantyStatuses.Active);
        var expiringSoon = SeedWarranty("BH-0002", 2, 10, "NCC Cơ Điện Miền Nam", "Biến tần Schneider 15kW", 3, today.AddDays(12), PurchaseWarrantyStatuses.Active);
        var healthyActive = SeedWarranty("BH-0003", 3, 10, "NCC Cơ Điện Miền Nam", "Tủ điện điều khiển MSB", 1, today.AddDays(90), PurchaseWarrantyStatuses.Active);
        var pending = SeedWarranty("BH-0004", 4, 10, "NCC Cơ Điện Miền Nam", "Van điện từ DN40", 4, null, PurchaseWarrantyStatuses.PendingAnchor);
        var voided = SeedWarranty("BH-0005", 5, 10, "NCC Cơ Điện Miền Nam", "Cảm biến áp suất Danfoss", 2, today.AddDays(10), PurchaseWarrantyStatuses.Void);
        await _db.SaveChangesAsync();

        var expiredList = await _service.ListAsync(null, null, null, "expired", null);
        Assert.Single(expiredList);
        Assert.Equal(staleExpired.Code, expiredList[0].Code);
        Assert.Equal(PurchaseWarrantyStatuses.Expired, expiredList[0].Status);
        Assert.Equal(-5, expiredList[0].DaysRemaining);
        Assert.False(expiredList[0].IsExpiringSoon);

        var expiringList = await _service.ListAsync(null, null, null, "expiring_soon", null);
        Assert.Single(expiringList);
        Assert.Equal(expiringSoon.Code, expiringList[0].Code);
        Assert.Equal(12, expiringList[0].DaysRemaining);
        Assert.True(expiringList[0].IsExpiringSoon);

        var activeList = await _service.ListAsync(null, null, null, "active", null);
        Assert.Equal(2, activeList.Count);
        Assert.Contains(activeList, x => x.Code == expiringSoon.Code && x.IsExpiringSoon);
        Assert.Contains(activeList, x => x.Code == healthyActive.Code && !x.IsExpiringSoon && x.DaysRemaining == 90);

        var pendingList = await _service.ListAsync(null, null, null, "pending_anchor", null);
        Assert.Single(pendingList);
        Assert.Equal(pending.Code, pendingList[0].Code);
        Assert.Null(pendingList[0].DaysRemaining);
        Assert.False(pendingList[0].IsExpiringSoon);

        var voidList = await _service.ListAsync(null, null, null, "void", null);
        Assert.Single(voidList);
        Assert.Equal(voided.Code, voidList[0].Code);

        var detail = await _service.GetByIdAsync(expiringSoon.Id);
        Assert.NotNull(detail);
        Assert.Equal(12, detail.DaysRemaining);
        Assert.True(detail.IsExpiringSoon);
    }

    [Fact]
    public async Task WmsNotificationService_EmitsExpiringSoonWarrantyBellNotifications_OnlyWithPermission()
    {
        var today = VietnamClock.Today;
        SeedWarranty("BH-EXP-01", 11, 20, "Công ty Thiết Bị Nhiệt", "Lò hơi đốt dầu 2 tấn", 1, today.AddDays(5));
        SeedWarranty("BH-EXP-02", 12, 20, "Công ty Thiết Bị Nhiệt", "Bơm cấp nước Grundfos", 2, today.AddDays(25));
        SeedWarranty("BH-OK-03", 13, 20, "Công ty Thiết Bị Nhiệt", "Bồn chứa inox 304", 1, today.AddDays(45));
        SeedWarranty("BH-PAST-04", 14, 20, "Công ty Thiết Bị Nhiệt", "Van cầu hơi DN50", 4, today.AddDays(-2));
        SeedWarranty("BH-VOID-05", 15, 20, "Công ty Thiết Bị Nhiệt", "Đồng hồ đo áp suất", 2, today.AddDays(3), PurchaseWarrantyStatuses.Void);
        await _db.SaveChangesAsync();

        var notifService = new WmsNotificationService(_db);

        var withoutPerm = await notifService.GetPendingAsync(["wms.imports.view:all"]);
        Assert.Equal(0, withoutPerm.WarrantyExpiringCount);
        Assert.DoesNotContain(withoutPerm.Items, i => i.Kind == "warranty_expiring");

        var withPerm = await notifService.GetPendingAsync(["purchasing.warranties.view"]);
        Assert.Equal(2, withPerm.WarrantyExpiringCount);
        Assert.Equal(2, withPerm.TotalCount);
        var item1 = Assert.Single(withPerm.Items, i => i.Id == "warranty-expiring:BH-EXP-01");
        Assert.Equal("warranty_expiring", item1.Kind);
        Assert.Equal("BH-EXP-01", item1.VoucherCode);
        Assert.Equal("Bảo hành sắp hết hạn", item1.Title);
        Assert.Equal("/purchasing/warranties", item1.Route);
        Assert.Contains("Còn 5 ngày", item1.ContextLabel);
        Assert.Contains(today.AddDays(5).ToString("dd/MM/yyyy"), item1.ContextLabel);
        Assert.Equal("Công ty Thiết Bị Nhiệt", item1.CreatedByName);
    }

    [Fact]
    public async Task ClaimWorkflow_Phase2_CreateUpdateProgressAndCloseFromInProgress()
    {
        var today = VietnamClock.Today;
        var w = SeedWarranty("BH-CLM-01", 21, 30, "Công ty Tự Động Hóa Á Châu", "Bộ điều khiển PLC Siemens", 5, today.AddDays(120));
        await _db.SaveChangesAsync();

        // Validation: AffectedQuantity > Quantity fails
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _service.CreateClaimAsync(w.Id, new CreatePurchaseWarrantyClaimRequest(
                "PLC báo lỗi nguồn 24VDC",
                null,
                Submit: true,
                AffectedQuantity: 6)));

        var created = await _service.CreateClaimAsync(w.Id, new CreatePurchaseWarrantyClaimRequest(
            "PLC báo lỗi nguồn 24VDC khi khởi động",
            "Phát hiện tại tủ điều khiển xưởng 2",
            Submit: true,
            Kind: PurchaseWarrantyClaimKinds.Warranty,
            AffectedQuantity: 2,
            SerialNumber: "SN-S7-1200-8891",
            SentToSupplierDate: today.AddDays(-7),
            SupplierContact: "Anh Minh - 0909123456",
            ExpectedReturnDate: today.AddDays(-1),
            Resolution: PurchaseWarrantyResolutions.Repair));

        Assert.Equal(PurchaseWarrantyClaimStatuses.Submitted, created.Status);
        Assert.Equal(2m, created.AffectedQuantity);
        Assert.Equal("SN-S7-1200-8891", created.SerialNumber);
        Assert.Equal(PurchaseWarrantyResolutions.Repair, created.Resolution);
        Assert.True(created.IsOverdueReturn);

        // Transition to in_progress & update resolution details
        var updated = await _service.UpdateClaimProgressAsync(created.Id, new UpdatePurchaseWarrantyClaimProgressRequest(
            Status: PurchaseWarrantyClaimStatuses.InProgress,
            Resolution: PurchaseWarrantyResolutions.Replace,
            ResolutionNote: "NCC đồng ý đổi mới module nguồn 24VDC",
            ExpectedReturnDate: today.AddDays(3)));

        Assert.NotNull(updated);
        Assert.Equal(PurchaseWarrantyClaimStatuses.InProgress, updated.Status);
        Assert.Equal(PurchaseWarrantyResolutions.Replace, updated.Resolution);
        Assert.Equal("NCC đồng ý đổi mới module nguồn 24VDC", updated.ResolutionNote);
        Assert.False(updated.IsOverdueReturn);

        // Close directly from in_progress
        var closed = await _service.CloseClaimAsync(created.Id, new ClosePurchaseWarrantyClaimRequest(5, "Xử lý nhanh, đúng hẹn"));
        Assert.NotNull(closed);
        Assert.Equal(PurchaseWarrantyClaimStatuses.Closed, closed.Status);
        Assert.Equal(5, closed.ServiceRating);
        Assert.False(closed.IsOverdueReturn);

        // Cannot update progress after closed
        await Assert.ThrowsAsync<PurchasingConflictException>(() =>
            _service.UpdateClaimProgressAsync(created.Id, new UpdatePurchaseWarrantyClaimProgressRequest(
                ResolutionNote: "Thử sửa sau khi đóng")));
    }

    [Fact]
    public async Task ClaimAttachments_UploadDownloadDelete_AndValidatesSizeAndExtension()
    {
        var today = VietnamClock.Today;
        var w = SeedWarranty("BH-ATT-01", 31, 40, "NCC Thiết Bị Điện", "Động cơ điện 3 pha 11kW", 2, today.AddDays(180));
        await _db.SaveChangesAsync();

        var claim = await _service.CreateClaimAsync(w.Id, new CreatePurchaseWarrantyClaimRequest(
            "Động cơ kêu bất thường ở bạc đạn", null, Submit: true));

        // Disallowed extension
        await using (var badStream = new MemoryStream(Encoding.UTF8.GetBytes("bad")))
        {
            await Assert.ThrowsAsync<PurchasingConflictException>(() =>
                _service.UploadClaimAttachmentAsync(claim.Id, "virus.exe", "application/octet-stream", 3, badStream));
        }

        // Oversized (> 15MB)
        await using (var emptyStream = new MemoryStream([1, 2, 3]))
        {
            await Assert.ThrowsAsync<PurchasingConflictException>(() =>
                _service.UploadClaimAttachmentAsync(claim.Id, "video.mp4", "video/mp4", 16L * 1024 * 1024, emptyStream));
        }

        // Valid upload
        var payload = Encoding.UTF8.GetBytes("fake-image-bytes");
        await using var goodStream = new MemoryStream(payload);
        var uploaded = await _service.UploadClaimAttachmentAsync(claim.Id, "anh-loi-bac-dan.jpg", "image/jpeg", payload.Length, goodStream);
        Assert.NotNull(uploaded);
        Assert.Equal("anh-loi-bac-dan.jpg", uploaded.FileName);
        Assert.Equal(payload.Length, uploaded.SizeBytes);

        var fileMeta = await _service.GetClaimAttachmentFileAsync(claim.Id, uploaded.Id);
        Assert.NotNull(fileMeta);
        Assert.Equal("anh-loi-bac-dan.jpg", fileMeta.Value.FileName);

        var detail = await _service.GetByIdAsync(w.Id);
        Assert.NotNull(detail);
        var claimInDetail = Assert.Single(detail.Claims);
        Assert.NotNull(claimInDetail.Attachments);
        Assert.Single(claimInDetail.Attachments);

        var deleted = await _service.DeleteClaimAttachmentAsync(claim.Id, uploaded.Id);
        Assert.True(deleted);
        Assert.Null(await _service.GetClaimAttachmentFileAsync(claim.Id, uploaded.Id));
    }

    [Fact]
    public async Task GetSupplierWarrantySummaryAsync_AggregatesCountsAndAverageRating()
    {
        var today = VietnamClock.Today;
        const int supplierId = 77;
        var w1 = SeedWarranty("BH-SUM-01", 41, supplierId, "NCC Tổng Hợp Việt", "Máy nén khí trục vít 30kW", 1, today.AddDays(15));
        var w2 = SeedWarranty("BH-SUM-02", 42, supplierId, "NCC Tổng Hợp Việt", "Bình tích áp 1000L", 2, today.AddDays(100));
        var w3 = SeedWarranty("BH-SUM-03", 43, supplierId, "NCC Tổng Hợp Việt", "Van xả nước tự động", 4, today.AddDays(-10));
        SeedWarranty("BH-SUM-04", 44, supplierId, "NCC Tổng Hợp Việt", "Lọc tách dầu", 2, today.AddDays(10), PurchaseWarrantyStatuses.Void);
        await _db.SaveChangesAsync();

        var c1 = await _service.CreateClaimAsync(w1.Id, new CreatePurchaseWarrantyClaimRequest("Rò rỉ dầu cổ trục", null, Submit: true));
        await _service.CloseClaimAsync(c1.Id, new ClosePurchaseWarrantyClaimRequest(4, "Khá tốt"));

        var c2 = await _service.CreateClaimAsync(w2.Id, new CreatePurchaseWarrantyClaimRequest("Đồng hồ áp suất sai lệch", null, Submit: true));
        await _service.UpdateClaimProgressAsync(c2.Id, new UpdatePurchaseWarrantyClaimProgressRequest(Status: PurchaseWarrantyClaimStatuses.InProgress));
        await _service.CloseClaimAsync(c2.Id, new ClosePurchaseWarrantyClaimRequest(5, "Xuất sắc"));

        await _service.CreateClaimAsync(w3.Id, new CreatePurchaseWarrantyClaimRequest("Van xả không đóng kín", null, Submit: true));

        var summary = await _service.GetSupplierWarrantySummaryAsync(supplierId);
        Assert.Equal(supplierId, summary.SupplierId);
        Assert.Equal(3, summary.TotalWarranties); // excludes void
        Assert.Equal(2, summary.ActiveWarranties); // w1 + w2
        Assert.Equal(1, summary.ExpiringSoonWarranties); // w1
        Assert.Equal(3, summary.TotalClaims);
        Assert.Equal(1, summary.OpenClaims);
        Assert.Equal(2, summary.RatedClaimsCount);
        Assert.Equal(4.5m, summary.AvgServiceRating);
    }

    private sealed class InMemoryFileStorage : IFileStorage
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

        public async Task<StoredFile> SaveAsync(Stream content, string relativePath, string contentType, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            var bytes = ms.ToArray();
            _files[relativePath] = bytes;
            return new StoredFile(relativePath, Path.GetFileName(relativePath), bytes.Length);
        }

        public StoredFileContent? Get(string storageKey) => null;

        public Task<StoredFileStream?> OpenReadAsync(string storageKey, CancellationToken ct = default)
        {
            if (!_files.TryGetValue(storageKey, out var bytes))
                return Task.FromResult<StoredFileStream?>(null);
            return Task.FromResult<StoredFileStream?>(
                new StoredFileStream(new MemoryStream(bytes), StoredFileStream.GuessContentType(storageKey), bytes.Length));
        }

        public Task<int> DeleteUnreferencedOlderThanAsync(
            IReadOnlySet<string> referencedKeys,
            DateTime olderThanUtc,
            CancellationToken ct = default) => Task.FromResult(0);
    }
}
