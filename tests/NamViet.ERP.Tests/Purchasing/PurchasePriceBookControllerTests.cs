using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Purchasing;

public sealed class PurchasePriceBookControllerTests
{
    [Fact]
    public void ItemByQuery_HasExpectedRoutePermissionAndFromQueryAttribute()
    {
        var method = typeof(PurchasePriceBookController).GetMethod(nameof(PurchasePriceBookController.ItemByQuery));
        Assert.NotNull(method);

        var httpGet = method.GetCustomAttribute<HttpGetAttribute>();
        Assert.NotNull(httpGet);
        Assert.Equal("item", httpGet.Template);

        var perm = method.GetCustomAttribute<RequirePermissionAttribute>();
        Assert.NotNull(perm);
        Assert.Equal("purchasing.pricebook.items.view", perm.Permission);
        Assert.True(PermissionCatalog.IsValid(perm.Permission));

        var codeParam = method.GetParameters().FirstOrDefault(p => p.Name == "code");
        Assert.NotNull(codeParam);
        Assert.NotNull(codeParam.GetCustomAttribute<FromQueryAttribute>());
    }

    [Theory]
    [InlineData("BAO-KIEN-120 kg/m3-ROCKWOOL-600x50x1200")]
    [InlineData("BAO-ONG-120 kg/m3-ROCKWOOL-Ø140x50x1000")]
    public async Task ItemByQuery_WithSlashInCode_PassesExactCodeAndReturnsOk(string code)
    {
        var expectedItem = new PriceBookItemDto(
            MaterialCode: code,
            MaterialName: "Bông khoáng Rockwool 120kg/m3",
            CategoryId: 1,
            CategoryName: "Bảo ôn",
            CeilingPrice: null,
            AbcClass: null,
            TechnicalSpec: null,
            GeneralTechnicalSpec: null,
            LatestPrice: 150_000m,
            LatestDate: new DateOnly(2026, 12, 1),
            LatestSupplierName: "Công ty Cách nhiệt Phương Nam",
            MinPrice: 150_000m,
            MaxPrice: 150_000m,
            AvgPrice: 150_000m,
            SupplierCount: 1,
            TrendPct: null,
            OverCeiling: false,
            EstimatePrice: null,
            EstimateDiff: null,
            EstimateDiffPct: null,
            HistoryCount: 1);
        var expectedDetail = new PriceBookItemDetailDto(expectedItem, []);

        var stub = new StubPurchasePriceBookService(_ => expectedDetail);
        var controller = new PurchasePriceBookController(stub, null!);

        var result = await controller.ItemByQuery(code, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(expectedDetail, ok.Value);
        Assert.Equal(code, stub.LastRequestedCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ItemByQuery_WhenCodeIsEmptyOrWhitespace_ReturnsBadRequest(string code)
    {
        var stub = new StubPurchasePriceBookService(_ => null);
        var controller = new PurchasePriceBookController(stub, null!);

        var result = await controller.ItemByQuery(code, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.Null(stub.LastRequestedCode);
    }

    [Fact]
    public async Task ItemByQuery_WhenItemNotFound_ReturnsNotFound()
    {
        const string code = "BAO-KIEN-120 kg/m3-ROCKWOOL-UNKNOWN";
        var stub = new StubPurchasePriceBookService(_ => null);
        var controller = new PurchasePriceBookController(stub, null!);

        var result = await controller.ItemByQuery(code, CancellationToken.None);

        Assert.IsType<NotFoundResult>(result.Result);
        Assert.Equal(code, stub.LastRequestedCode);
    }

    [Theory]
    [InlineData(nameof(PurchasePriceBookController.Items), "purchasing.pricebook.items.view")]
    [InlineData(nameof(PurchasePriceBookController.Item), "purchasing.pricebook.items.view")]
    [InlineData(nameof(PurchasePriceBookController.ItemByQuery), "purchasing.pricebook.items.view")]
    [InlineData(nameof(PurchasePriceBookController.Matrix), "purchasing.pricebook.matrix.view")]
    [InlineData(nameof(PurchasePriceBookController.Categories), "purchasing.pricebook.groups.view")]
    [InlineData(nameof(PurchasePriceBookController.Estimates), "purchasing.pricebook.estimates.view")]
    [InlineData(nameof(PurchasePriceBookController.Margins), "purchasing.pricebook.margins.view")]
    [InlineData(nameof(PurchasePriceBookController.UpsertSellPrice), "purchasing.pricebook.update")]
    [InlineData(nameof(PurchasePriceBookController.UpsertEstimatePrice), "purchasing.pricebook.update")]
    public void Endpoints_RequireExpectedIndependentPermission(string methodName, string expectedPermission)
    {
        var method = typeof(PurchasePriceBookController).GetMethod(methodName);
        Assert.NotNull(method);

        var perm = method.GetCustomAttribute<RequirePermissionAttribute>();
        Assert.NotNull(perm);
        Assert.Equal(expectedPermission, perm.Permission);
        Assert.True(PermissionCatalog.IsValid(perm.Permission));
    }

    private sealed class StubPurchasePriceBookService(
        Func<string, PriceBookItemDetailDto?> getItemHandler) : IPurchasePriceBookService
    {
        public string? LastRequestedCode { get; private set; }

        public Task<PriceBookItemDetailDto?> GetItemAsync(string materialCode, CancellationToken ct = default)
        {
            LastRequestedCode = materialCode;
            return Task.FromResult(getItemHandler(materialCode));
        }

        public Task<IReadOnlyList<PriceBookItemDto>> ListItemsAsync(
            string? search, int? categoryId, DateOnly? fromDate, DateOnly? toDate, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<PriceBookMatrixDto> MatrixAsync(int categoryId, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<PriceBookCategoryRowDto>> CategoriesAsync(CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<PriceBookMarginRowDto>> MarginsAsync(CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<PurchaseSellPriceDto> UpsertSellPriceAsync(
            UpsertPurchaseSellPriceRequest request, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<IReadOnlyList<PriceBookEstimateRowDto>> EstimatesAsync(CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<PurchaseItemEstimatePriceDto> UpsertEstimatePriceAsync(
            UpsertPurchaseItemEstimatePriceRequest request, CancellationToken ct = default) =>
            throw new NotImplementedException();
    }
}
