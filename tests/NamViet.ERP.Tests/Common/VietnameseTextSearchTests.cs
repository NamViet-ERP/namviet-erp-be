using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Modules.Hr.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.Tests.Wms;

using Xunit.Abstractions;

namespace NamViet.ERP.Tests.Common;

public sealed class VietnameseTextSearchTests(ITestOutputHelper output) : IDisposable
{
    private readonly WarehouseDbContext _db = new(
        new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"vi-search-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);

    public void Dispose()
    {
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("   \t\r\n  ", "")]
    [InlineData("CÔNG TY TNHH THÉP THÀNH HÀ", "cong ty tnhh thep thanh ha")]
    [InlineData("  CÔNG   TY   ĐIỆN   MÁY  ", "cong ty dien may")]
    [InlineData("Đường ống nước Bình Minh", "duong ong nuoc binh minh")]
    [InlineData("ăằắẳẵặ âầấẩẫậ êềếểễệ ôồốổỗộ ơờớởỡợ ưừứửữự ỳýỷỹỵ đĐ", "aaaaaa aaaaaa eeeeee oooooo oooooo uuuuuu yyyyy dd")]
    [InlineData("ĂẰẮẲẴẶ ÂẦẤẨẪẬ ÊỀẾỂỄỆ ÔỒỐỔỖỘ ƠỜỚỞỠỢ ƯỪỨỬỮỰ ỲÝỶỸỴ", "aaaaaa aaaaaa eeeeee oooooo oooooo uuuuuu yyyyy")]
    [InlineData("Tha\u0300nh Ha\u0300 \u0110i\u00ea\u0323n", "thanh ha dien")]
    [InlineData("Ｔｈａｎｈ　Ｈａ̀", "thanh ha")]
    public void Fold_normalizes_case_diacritics_d_stroke_and_whitespace(string? input, string expected)
    {
        Assert.Equal(expected, VietnameseTextSearch.Fold(input));
    }

    [Fact]
    public void PostgresTranslate_mapping_matches_Fold_for_every_precomposed_character()
    {
        var from = VietnameseTextSearch.PostgresTranslateFromChars;
        var to = VietnameseTextSearch.PostgresTranslateToChars;

        Assert.Equal(134, to.Length);
        Assert.Equal(142, from.Length);

        for (var i = 0; i < to.Length; i++)
        {
            var folded = VietnameseTextSearch.Fold(from[i].ToString());
            Assert.Equal(to[i].ToString(), folded);
        }
    }

    [Theory]
    [InlineData("CÔNG TY TNHH THÉP THÀNH HÀ", "Thanh", true)]
    [InlineData("CÔNG TY TNHH THÉP THÀNH HÀ", "thanh ha", true)]
    [InlineData("CÔNG TY TNHH THÉP THÀNH HÀ", "THEP", true)]
    [InlineData("CÔNG TY TNHH THÉP THÀNH HÀ", "thành", true)]
    [InlineData("CÔNG TY ĐIỆN MÁY ĐÔNG Á", "dien", true)]
    [InlineData("CÔNG TY ĐIỆN MÁY ĐÔNG Á", "điện máy", true)]
    [InlineData("Hợp đồng nguyên tắc", "hop dong", true)]
    [InlineData("Nguyễn Văn A", "nguyen van a", true)]
    [InlineData("Nguyễn Văn A", "   ", false)]
    [InlineData("Nguyễn Văn A", null, false)]
    [InlineData(null, "thanh", false)]
    [InlineData("CÔNG TY THÉP", "nhôm", false)]
    public void Contains_matches_case_and_accent_insensitively(string? source, string? query, bool expected)
    {
        Assert.Equal(expected, VietnameseTextSearch.Contains(source, query));
    }

    [Fact]
    public async Task SupplierDirectoryService_search_matches_unaccented_and_mixed_case_queries()
    {
        _db.Suppliers.AddRange(
            new Supplier { SupplierCode = "NCC-0001", SupplierName = "CÔNG TY TNHH THÉP THÀNH HÀ", TaxCode = "0301112223" },
            new Supplier { SupplierCode = "NCC-0002", SupplierName = "CÔNG TY ĐIỆN MÁY ĐÔNG Á", TaxCode = "0309998887" });
        await _db.SaveChangesAsync();

        var service = new SupplierDirectoryService(_db, new FakeCurrentUser());

        var byThanh = await service.GetAllAsync(search: "Thanh");
        Assert.Single(byThanh.Items);
        Assert.Equal("NCC-0001", byThanh.Items[0].SupplierCode);

        var byThep = await service.GetAllAsync(search: "  thep   thanh ");
        Assert.Single(byThep.Items);
        Assert.Equal("NCC-0001", byThep.Items[0].SupplierCode);

        var byDien = await service.GetAllAsync(search: "dien may dong a");
        Assert.Single(byDien.Items);
        Assert.Equal("NCC-0002", byDien.Items[0].SupplierCode);

        var byCodeLower = await service.GetAllAsync(search: "ncc-0002");
        Assert.Single(byCodeLower.Items);
        Assert.Equal("NCC-0002", byCodeLower.Items[0].SupplierCode);
    }

    [Fact]
    public async Task MaterialsController_search_matches_unaccented_and_mixed_case_queries()
    {
        _db.MaterialCategories.Add(new MaterialCategory { Id = 1, Code = "CAT-01", Name = "Vật tư", Level = 1, IsActive = true });
        _db.Materials.AddRange(
            new Material { MaterialCode = "VT-THEP-01", MaterialName = "Thép hình H200 Hòa Phát", Unit = "kg", CategoryId = 1, IsActive = true },
            new Material { MaterialCode = "VT-DIEN-01", MaterialName = "Dây cáp điện Cadivi", Unit = "m", CategoryId = 1, IsActive = true });
        await _db.SaveChangesAsync();

        var controller = new MaterialsController(_db, new MaterialImportExcelService(_db));

        var result1 = await controller.GetAll(search: "hoa phat");
        var ok1 = Assert.IsType<OkObjectResult>(result1.Result);
        var paged1 = Assert.IsType<PagedResult<MaterialDto>>(ok1.Value);
        Assert.Single(paged1.Items);
        Assert.Equal("VT-THEP-01", paged1.Items[0].MaterialCode);

        var result1b = await controller.GetAll(search: "thep hinh");
        var ok1b = Assert.IsType<OkObjectResult>(result1b.Result);
        var paged1b = Assert.IsType<PagedResult<MaterialDto>>(ok1b.Value);
        Assert.Single(paged1b.Items);
        Assert.Equal("VT-THEP-01", paged1b.Items[0].MaterialCode);

        var result2 = await controller.GetAll(search: "DAY CAP DIEN");
        var ok2 = Assert.IsType<OkObjectResult>(result2.Result);
        var paged2 = Assert.IsType<PagedResult<MaterialDto>>(ok2.Value);
        Assert.Single(paged2.Items);
        Assert.Equal("VT-DIEN-01", paged2.Items[0].MaterialCode);
    }

    [Fact]
    public async Task PurchasePlan_and_PurchaseOrder_search_match_vietnamese_without_accents()
    {
        _db.Projects.Add(new Project { ProjectCode = "DA-BT", ProjectName = "Dự án Bến Thành" });
        _db.PurchasePlans.Add(new PurchasePlan
        {
            Code = "KHMH-001",
            ProjectCode = "DA-BT",
            Status = PurchasePlanStatuses.Approved,
            Note = "Đặt mua thép xây dựng đợt 1",
        });
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-001",
            PlanCode = "KHMH-001",
            ProjectCode = "DA-BT",
            SupplierNameSnapshot = "Công ty TNHH Thép Thành Hà",
            Note = "Giao hàng công trình Bến Thành",
        });
        await _db.SaveChangesAsync();

        var user = new FakeCurrentUser();
        var activity = new FakeActivityEventWriter();
        var planService = new PurchasePlanService(
            _db,
            new PurchasePlanCodeGenerator(_db),
            user,
            activity,
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator());
        var orderService = new PurchaseOrderService(
            _db,
            new PurchaseOrderCodeGenerator(_db),
            planService,
            user,
            activity,
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(),
            new UpdatePurchaseOrderRequestValidator());

        var plans = await planService.ListAsync(1, 20, null, null, null, "ben thanh", null, null, null);
        Assert.Single(plans.Items);
        Assert.Equal("KHMH-001", plans.Items[0].Code);

        var plansByNote = await planService.ListAsync(1, 20, null, null, null, "dat mua thep", null, null, null);
        Assert.Single(plansByNote.Items);

        var orders = await orderService.ListAsync(1, 20, null, null, null, null, null, null, null, "thanh ha");
        Assert.Single(orders.Items);
        Assert.Equal("PO-001", orders.Items[0].Code);
    }

    [Fact]
    public async Task PurchaseOrder_planCode_filter_matches_partial_and_case_insensitive()
    {
        _db.Projects.Add(new Project { ProjectCode = "DA-BT", ProjectName = "Dự án Bến Thành" });
        _db.PurchaseOrders.AddRange(
            new PurchaseOrder
            {
                Code = "PO-010",
                PlanCode = "KHMH-0018",
                ProjectCode = "DA-BT",
                SupplierNameSnapshot = "Nhà cung cấp A",
            },
            new PurchaseOrder
            {
                Code = "PO-011",
                PlanCode = "MHPS-0002",
                ProjectCode = "DA-BT",
                SupplierNameSnapshot = "Nhà cung cấp B",
            },
            new PurchaseOrder
            {
                Code = "PO-012",
                PlanCode = "DXVT-0005",
                ProjectCode = "DA-BT",
                SupplierNameSnapshot = "Nhà cung cấp C",
            });
        await _db.SaveChangesAsync();

        var user = new FakeCurrentUser();
        var activity = new FakeActivityEventWriter();
        var planService = new PurchasePlanService(
            _db,
            new PurchasePlanCodeGenerator(_db),
            user,
            activity,
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator());
        var orderService = new PurchaseOrderService(
            _db,
            new PurchaseOrderCodeGenerator(_db),
            planService,
            user,
            activity,
            new FakeFileStorage(),
            new CreatePurchaseOrderRequestValidator(),
            new UpdatePurchaseOrderRequestValidator());

        var byMh = await orderService.ListAsync(1, 20, null, "MH", null, null, null, null, null, null);
        Assert.Equal(2, byMh.Items.Count);
        Assert.Contains(byMh.Items, o => o.PlanCode == "KHMH-0018");
        Assert.Contains(byMh.Items, o => o.PlanCode == "MHPS-0002");

        var byLowerPartial = await orderService.ListAsync(1, 20, null, "khmh-001", null, null, null, null, null, null);
        Assert.Single(byLowerPartial.Items);
        Assert.Equal("PO-010", byLowerPartial.Items[0].Code);

        var byExact = await orderService.ListAsync(1, 20, null, "MHPS-0002", null, null, null, null, null, null);
        Assert.Single(byExact.Items);
        Assert.Equal("PO-011", byExact.Items[0].Code);
    }

    [Fact]
    public async Task SupplierGroupService_and_WmsVoucherExportFilters_match_unaccented_vietnamese()
    {
        _db.SupplierGroups.AddRange(
            new SupplierGroup { Id = 10, Name = "Vật tư Điện & Tự động hóa", Description = "Thiết bị đóng cắt" },
            new SupplierGroup { Id = 11, Name = "Thép kết cấu", Description = "Thép hình, thép tấm" });
        await _db.SaveChangesAsync();

        var groupService = new SupplierGroupService(_db);
        var groups = await groupService.ListAsync("tu dong hoa", 1, 20);
        Assert.Single(groups.Items);
        Assert.Equal(10, groups.Items[0].Id);

        var rows = new[]
        {
            new { Status = "approved", Voucher = "PX-001", Customer = "Công ty Điện lực Miền Nam" },
            new { Status = "approved", Voucher = "PX-002", Customer = "Công ty Thép Hòa Phát" },
        };

        var filtered = WmsVoucherExportFilters.FilterRows(
            rows,
            status: "all",
            search: "dien luc mien nam",
            statusSelector: r => r.Status,
            r => r.Voucher,
            r => r.Customer);
        Assert.Single(filtered);
        Assert.Equal("PX-001", filtered[0].Voucher);
    }

    [Fact]
    public void Npgsql_translates_VietnameseTextSearch_Fold_to_native_Postgres_translate_SQL()
    {
        var q = VietnameseTextSearch.Fold("Thanh Hà");

        var warehouseOptions = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseNpgsql("Host=localhost;Database=verify;Username=u;Password=p")
            .Options;
        using var warehouseDb = new WarehouseDbContext(warehouseOptions);

        var supplierSql = warehouseDb.Suppliers
            .Where(s =>
                VietnameseTextSearch.Fold(s.SupplierName).Contains(q)
                || VietnameseTextSearch.Fold(s.SupplierCode).Contains(q)
                || VietnameseTextSearch.Fold(s.TaxCode).Contains(q))
            .ToQueryString();

        output.WriteLine("=== Supplier Npgsql SQL ===");
        output.WriteLine(supplierSql);

        Assert.Contains("translate(lower(coalesce(", supplierSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(VietnameseTextSearch.PostgresTranslateToChars, supplierSql, StringComparison.Ordinal);

        var planSql = warehouseDb.PurchasePlans
            .Where(p =>
                VietnameseTextSearch.Fold(p.Code).Contains(q)
                || (p.Project != null && VietnameseTextSearch.Fold(p.Project.ProjectName).Contains(q)))
            .ToQueryString();
        Assert.Contains("translate(lower(coalesce(", planSql, StringComparison.OrdinalIgnoreCase);

        var hrOptions = new DbContextOptionsBuilder<HrDbContext>()
            .UseNpgsql("Host=localhost;Database=verify;Username=u;Password=p")
            .Options;
        using var hrDb = new HrDbContext(hrOptions);
        var candidateSql = hrDb.Candidates
            .Where(c => VietnameseTextSearch.Fold(c.FullName).Contains(q))
            .ToQueryString();
        Assert.Contains("translate(lower(coalesce(", candidateSql, StringComparison.OrdinalIgnoreCase);

        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql("Host=localhost;Database=verify;Username=u;Password=p")
            .Options;
        using var identityDb = new IdentityDbContext(identityOptions);
        var userSql = identityDb.Users
            .Where(u => VietnameseTextSearch.Fold(u.Name).Contains(q))
            .ToQueryString();
        Assert.Contains("translate(lower(coalesce(", userSql, StringComparison.OrdinalIgnoreCase);
    }
}
