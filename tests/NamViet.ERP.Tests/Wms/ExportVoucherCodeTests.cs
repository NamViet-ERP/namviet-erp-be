using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers.Wms;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Tests.Wms;

public sealed class ExportVoucherCodeTests : IDisposable
{
    private readonly WmsVoucherTestContext _ctx = new();
    private readonly CreateExportValidator _validator = new();

    public ExportVoucherCodeTests()
    {
        _ctx.SeedProjectStock("MAT-001", 40m);
    }

    public void Dispose()
    {
        _ctx.Dispose();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("XK61042")]
    [InlineData("  XK-2026_01.A  ")]
    public void Validator_accepts_empty_or_valid_voucher_codes(string voucherCode)
    {
        var result = _validator.Validate(NewDraftExport(voucherCode));
        Assert.True(result.IsValid);
    }

    [Fact]
    public void Validator_rejects_voucher_code_over_50_chars()
    {
        var result = _validator.Validate(NewDraftExport(new string('A', 51)));
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == "Mã phiếu xuất tối đa 50 ký tự.");
    }

    [Theory]
    [InlineData("XK 01")]
    [InlineData("XK/01")]
    public void Validator_rejects_spaces_and_disallowed_characters(string voucherCode)
    {
        var result = _validator.Validate(NewDraftExport(voucherCode));
        Assert.False(result.IsValid);
        Assert.Contains(
            result.Errors,
            e => e.ErrorMessage == "Mã phiếu xuất chỉ được gồm chữ, số và ký tự '-', '_', '.' (không chứa khoảng trắng).");
    }

    [Fact]
    public async Task CreateAsync_auto_generates_XK_0001_when_voucher_code_is_empty()
    {
        var created = await _ctx.Exports.CreateAsync(NewDraftExport(""));
        Assert.Equal("XK-0001", created.VoucherCode);
    }

    [Fact]
    public async Task CreateAsync_saves_trimmed_custom_voucher_code_when_unused()
    {
        var created = await _ctx.Exports.CreateAsync(NewDraftExport("  XK61042  "));
        Assert.Equal("XK61042", created.VoucherCode);
    }

    [Fact]
    public async Task CreateAsync_throws_DomainRuleException_when_voucher_code_duplicates_case_insensitively()
    {
        await _ctx.Exports.CreateAsync(NewDraftExport("XK61042"));

        var ex = await Assert.ThrowsAsync<DomainRuleException>(
            () => _ctx.Exports.CreateAsync(NewDraftExport("xk61042")));
        Assert.Contains("xk61042", ex.Message);
        Assert.Contains("đã tồn tại", ex.Message);
    }

    [Fact]
    public async Task Controller_Create_returns_BadRequest_when_duplicate_voucher_code_throws_DomainRuleException()
    {
        await _ctx.Exports.CreateAsync(NewDraftExport("XK61042"));

        var admin = new FakeCurrentUser
        {
            Roles = [RolePermissionTemplates.AdminRole],
            Permissions = [],
        };
        var controller = new ExportsController(
            _ctx.Exports,
            null!,
            _validator,
            new ProjectWarehouseAccessService(_ctx.Db, admin),
            _ctx.Db,
            admin);

        var action = await controller.Create(NewDraftExport("xk61042"), default);
        var badRequest = Assert.IsType<BadRequestObjectResult>(action.Result);
        Assert.Contains("xk61042", Assert.IsType<string>(badRequest.Value));
    }

    private static CreateExportDto NewDraftExport(string voucherCode) =>
        new(
            VoucherCode: voucherCode,
            Date: "24/12/2026",
            SoCode: "SO-001",
            Customer: "Công ty TNHH Chain Yarn",
            WarehouseId: WmsWarehouseIds.General,
            Items: [WmsVoucherTestContext.ExportLine(1m)],
            Status: "draft",
            CreatedBy: "Thủ kho A",
            Note: "",
            Project: "DA-TEST");
}
