using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.Tests.Wms;

namespace NamViet.ERP.Tests.Purchasing;

public class PurchasePlanCatalogFallbackTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly FakeCurrentUser _user = new();
    private readonly PurchasePlanService _planService;

    public PurchasePlanCatalogFallbackTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"plan-catalog-fallback-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);

        _planService = new PurchasePlanService(
            _db,
            new PurchasePlanCodeGenerator(_db),
            _user,
            new FakeActivityEventWriter(),
            new CreatePurchasePlanRequestValidator(),
            new UpdatePurchasePlanRequestValidator());

        SeedMasterData();
    }

    private void SeedMasterData()
    {
        _db.Projects.Add(new Project { ProjectCode = "DA-CAT-01", ProjectName = "Dự án Catalog Fallback" });

        // 3-level hierarchy: Level 1 (DanhMuc) -> Level 2 (NhomVatTu) -> Level 3 (LoaiVatTu)
        _db.MaterialCategories.AddRange(
            new MaterialCategory
            {
                Id = 1,
                Name = "Vật tư cơ khí",
                Code = "DM-CK",
                Level = 1,
                ParentId = null,
                IsActive = true,
            },
            new MaterialCategory
            {
                Id = 2,
                Name = "Thép hình & tấm",
                Code = "NVT-THEP",
                Level = 2,
                ParentId = 1,
                IsActive = true,
            },
            new MaterialCategory
            {
                Id = 3,
                Name = "Thép tấm chịu nhiệt",
                Code = "LVT-THEP-TAM",
                Level = 3,
                ParentId = 2,
                IsActive = true,
            });

        _db.Materials.AddRange(
            new Material
            {
                MaterialCode = "MAT-BOTH",
                MaterialName = "Thép tấm A515",
                Unit = "tấm",
                CategoryId = 3, // resolves to Level 2 NhomVatTu: "Thép hình & tấm"
                TechnicalSpec = "  2010x9640x16mm  ",
                GeneralTechnicalSpec = "  Tiêu chuẩn ASTM A515 Gr.70  ",
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "MAT-GEN-ONLY",
                MaterialName = "Van bướm tay gạt",
                Unit = "cái",
                CategoryId = 1, // resolves to Level 1 DanhMuc: "Vật tư cơ khí"
                TechnicalSpec = null,
                GeneralTechnicalSpec = "  DN100 PN16 thân gang đĩa inox  ",
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "MAT-TECH-ONLY",
                MaterialName = "Ống thép đúc",
                Unit = "cây",
                CategoryId = 2,
                TechnicalSpec = "  DN80 SCH40 L=6m  ",
                GeneralTechnicalSpec = "   ",
                IsActive = true,
            });

        _db.ServiceExpenseItems.Add(new ServiceExpenseItem
        {
            Id = 1,
            Code = "DV-VC-01",
            Name = "Vận chuyển thiết bị",
            Type = "service",
            Unit = "Chuyến",
            Description = "  Vận chuyển từ xưởng đến công trường  ",
            IsActive = true,
        });

        _db.SaveChanges();
    }

    [Theory]
    [InlineData(PurchasePlanKinds.Plan)]
    [InlineData(PurchasePlanKinds.Adhoc)]
    public async Task CreateAsync_AutoPopulatesCategorySpecDescriptionFromCatalog_AndPreservesExplicitValues(string kind)
    {
        var created = await _planService.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: "DA-CAT-01",
            Note: $"Test fallback {kind}",
            Kind: kind,
            Lines:
            [
                // 1) Material with both TechnicalSpec & GeneralTechnicalSpec, fields omitted -> full fallback
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-BOTH",
                    ProductName: "Thép tấm A515",
                    Unit: "tấm",
                    Quantity: 4m,
                    BudgetUnitPrice: 1_000_000m),
                // 2) Material with only GeneralTechnicalSpec, fields omitted -> Spec = GeneralTechnicalSpec, Description = null
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-GEN-ONLY",
                    ProductName: "Van bướm tay gạt",
                    Unit: "cái",
                    Quantity: 2m,
                    BudgetUnitPrice: 500_000m),
                // 3) Material with explicit caller values -> preserved untouched (trimmed)
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-BOTH",
                    ProductName: "Thép tấm A515",
                    Unit: "tấm",
                    Quantity: 1m,
                    Category: "  Nhóm riêng  ",
                    Spec: "  Quy cách riêng  ",
                    Description: "  Diễn giải riêng  ",
                    BudgetUnitPrice: 1_000_000m),
                // 4) ServiceExpenseItem with Description omitted -> Description from ServiceExpenseItem.Description
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "DV-VC-01",
                    ProductName: "Vận chuyển thiết bị",
                    Unit: "Chuyến",
                    Quantity: 1m,
                    LineType: PurchasePlanLineTypes.Service,
                    BudgetUnitPrice: 2_000_000m),
            ]));

        Assert.Equal(kind, created.Kind);
        Assert.Equal(4, created.Lines.Count);

        var bothAuto = created.Lines[0];
        Assert.Equal("Thép hình & tấm", bothAuto.Category);
        Assert.Equal("2010x9640x16mm", bothAuto.Spec);
        Assert.Equal("Tiêu chuẩn ASTM A515 Gr.70", bothAuto.Description);

        var genOnlyAuto = created.Lines[1];
        Assert.Equal("Vật tư cơ khí", genOnlyAuto.Category);
        Assert.Equal("DN100 PN16 thân gang đĩa inox", genOnlyAuto.Spec);
        Assert.Null(genOnlyAuto.Description);

        var explicitLine = created.Lines[2];
        Assert.Equal("Nhóm riêng", explicitLine.Category);
        Assert.Equal("Quy cách riêng", explicitLine.Spec);
        Assert.Equal("Diễn giải riêng", explicitLine.Description);

        var serviceLine = created.Lines[3];
        Assert.Null(serviceLine.Category);
        Assert.Null(serviceLine.Spec);
        Assert.Equal("Vận chuyển từ xưởng đến công trường", serviceLine.Description);
    }

    [Fact]
    public async Task UpdateAsync_DoesNotRePopulateClearedFieldsOnDraftPlan()
    {
        var created = await _planService.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: "DA-CAT-01",
            Note: "Draft",
            Kind: PurchasePlanKinds.Plan,
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-BOTH",
                    ProductName: "Thép tấm A515",
                    Unit: "tấm",
                    Quantity: 2m,
                    BudgetUnitPrice: 1_000_000m),
            ]));

        Assert.Equal("Thép hình & tấm", created.Lines[0].Category);

        var updated = (await _planService.UpdateAsync(
            created.Code,
            new UpdatePurchasePlanRequest(
                Note: "Draft updated",
                Status: null,
                Lines:
                [
                    new CreatePurchasePlanLineRequest(
                        MaterialCode: "MAT-BOTH",
                        ProductName: "Thép tấm A515",
                        Unit: "tấm",
                        Quantity: 2m,
                        Category: null,
                        Spec: "   ",
                        Description: null,
                        BudgetUnitPrice: 1_000_000m),
                ])))!;

        Assert.Null(updated.Lines[0].Category);
        Assert.Null(updated.Lines[0].Spec);
        Assert.Null(updated.Lines[0].Description);
    }

    [Fact]
    public async Task ConfirmImportAsync_AutoPopulatesCategorySpecDescription_WhenOmittedInExcelPayload()
    {
        var imported = await _planService.ConfirmImportAsync(new ConfirmPurchasePlanImportRequest(
            ProjectCode: "DA-CAT-01",
            Note: "Import test",
            Lines:
            [
                new PurchasePlanImportLinePreviewDto(
                    RowNumber: 2,
                    LineNo: 1,
                    SystemName: "Hệ kết cấu",
                    Category: null,
                    MaterialCode: "MAT-BOTH",
                    ProductName: "Thép tấm A515",
                    Spec: "   ",
                    Unit: "tấm",
                    Quantity: 5m,
                    KgPerUnit: null,
                    LineNote: null,
                    PurchaseStatus: null,
                    StatusNote: null,
                    BudgetUnitPrice: 100_000m,
                    BudgetAmount: 500_000m,
                    ProposalKgPerUnit: null,
                    ProposalUnitPrice: null,
                    ProposalAmount: null,
                    ProposalSupplierName: null,
                    ProposalNote: null,
                    ProposalStatus: null,
                    RequiredDate: null,
                    OrderedDate: null,
                    ExpectedDeliveryDate: null,
                    ActualReceiptDate: null,
                    DeliveryNote: null,
                    PurchaseKgPerUnit: null,
                    PurchaseUnitPrice: null,
                    PurchaseAmount: null,
                    PurchaseSupplierName: null,
                    PurchaseNote: null,
                    SelectedUnitPrice: null,
                    SelectedAmount: null,
                    SelectedSupplierName: null,
                    SelectionReason: null,
                    Quotes: [],
                    IsValid: true,
                    LineType: PurchasePlanLineTypes.Material,
                    Description: null),
                new PurchasePlanImportLinePreviewDto(
                    RowNumber: 3,
                    LineNo: 2,
                    SystemName: null,
                    Category: "Nhóm Excel",
                    MaterialCode: "MAT-TECH-ONLY",
                    ProductName: "Ống thép đúc",
                    Spec: "Quy cách Excel",
                    Unit: "cây",
                    Quantity: 3m,
                    KgPerUnit: null,
                    LineNote: null,
                    PurchaseStatus: null,
                    StatusNote: null,
                    BudgetUnitPrice: 200_000m,
                    BudgetAmount: 600_000m,
                    ProposalKgPerUnit: null,
                    ProposalUnitPrice: null,
                    ProposalAmount: null,
                    ProposalSupplierName: null,
                    ProposalNote: null,
                    ProposalStatus: null,
                    RequiredDate: null,
                    OrderedDate: null,
                    ExpectedDeliveryDate: null,
                    ActualReceiptDate: null,
                    DeliveryNote: null,
                    PurchaseKgPerUnit: null,
                    PurchaseUnitPrice: null,
                    PurchaseAmount: null,
                    PurchaseSupplierName: null,
                    PurchaseNote: null,
                    SelectedUnitPrice: null,
                    SelectedAmount: null,
                    SelectedSupplierName: null,
                    SelectionReason: null,
                    Quotes: [],
                    IsValid: true,
                    LineType: PurchasePlanLineTypes.Material,
                    Description: "Diễn giải Excel"),
            ]));

        Assert.Equal(2, imported.Lines.Count);

        var line1 = imported.Lines[0];
        Assert.Equal("Thép hình & tấm", line1.Category);
        Assert.Equal("2010x9640x16mm", line1.Spec);
        Assert.Equal("Tiêu chuẩn ASTM A515 Gr.70", line1.Description);

        var line2 = imported.Lines[1];
        Assert.Equal("Nhóm Excel", line2.Category);
        Assert.Equal("Quy cách Excel", line2.Spec);
        Assert.Equal("Diễn giải Excel", line2.Description);
    }

    [Fact]
    public async Task Revision_UpdateAndApproveL2_AutoPopulatesAddedAndChangedLines_WhilePreservingExplicitClearing()
    {
        var created = await _planService.CreateAsync(new CreatePurchasePlanRequest(
            ProjectCode: "DA-CAT-01",
            Note: "Gốc",
            Kind: PurchasePlanKinds.Plan,
            Lines:
            [
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-BOTH",
                    ProductName: "Thép tấm A515",
                    Unit: "tấm",
                    Quantity: 4m,
                    BudgetUnitPrice: 1_000_000m),
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-GEN-ONLY",
                    ProductName: "Van bướm tay gạt",
                    Unit: "cái",
                    Quantity: 2m,
                    BudgetUnitPrice: 500_000m),
            ]));
        await _planService.SubmitAsync(created.Code);
        await _planService.ApproveL1Async(created.Code);
        var approvedPlan = (await _planService.ApproveL2Async(created.Code))!;

        var existingKeepMatLineId = approvedPlan.Lines[0].Id;
        var existingSwitchMatLineId = approvedPlan.Lines[1].Id;

        var rev = (await _planService.CreateRevisionAsync(
            approvedPlan.Code,
            new CreatePurchasePlanRevisionRequest("Bổ sung vật tư & dịch vụ")))!;

        var updatedRev = (await _planService.UpdateRevisionAsync(
            approvedPlan.Code,
            rev.Id,
            new UpdatePurchasePlanRevisionRequest(
                Reason: "Bổ sung dòng mới từ danh mục",
                Note: null,
                Lines:
                [
                    // Existing line with unchanged MaterialCode where caller explicitly cleared Category/Spec/Description -> stays null
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: existingKeepMatLineId,
                        MaterialCode: "MAT-BOTH",
                        ProductName: "Thép tấm A515",
                        Unit: "tấm",
                        Quantity: 5m,
                        Category: null,
                        Spec: null,
                        Description: null,
                        BudgetUnitPrice: 1_000_000m),
                    // Existing line whose MaterialCode changed -> falls back to new material catalog
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: existingSwitchMatLineId,
                        MaterialCode: "MAT-TECH-ONLY",
                        ProductName: "Ống thép đúc",
                        Unit: "cây",
                        Quantity: 6m,
                        Category: null,
                        Spec: null,
                        Description: null,
                        BudgetUnitPrice: 300_000m),
                    // Newly added material line (PlanLineId = null) with omitted fields -> falls back to catalog
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: null,
                        MaterialCode: "MAT-BOTH",
                        ProductName: "Thép tấm A515",
                        Unit: "tấm",
                        Quantity: 2m,
                        BudgetUnitPrice: 1_000_000m),
                    // Newly added material line with explicit values -> preserved untouched
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: null,
                        MaterialCode: "MAT-BOTH",
                        ProductName: "Thép tấm A515",
                        Unit: "tấm",
                        Quantity: 1m,
                        Category: "Nhóm tự nhập",
                        Spec: "Quy cách tự nhập",
                        Description: "Diễn giải tự nhập",
                        BudgetUnitPrice: 1_000_000m),
                    // Newly added ServiceExpenseItem line -> Description from ServiceExpenseItem
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: null,
                        LineType: PurchasePlanLineTypes.Service,
                        MaterialCode: "DV-VC-01",
                        ProductName: "Vận chuyển thiết bị",
                        Unit: "Chuyến",
                        Quantity: 1m,
                        BudgetUnitPrice: 2_000_000m),
                ])))!;

        Assert.Equal(5, updatedRev.Lines.Count);
        Assert.Null(updatedRev.Lines[0].Category);
        Assert.Null(updatedRev.Lines[0].Spec);
        Assert.Null(updatedRev.Lines[0].Description);

        Assert.Equal("Thép hình & tấm", updatedRev.Lines[1].Category);
        Assert.Equal("DN80 SCH40 L=6m", updatedRev.Lines[1].Spec);
        Assert.Null(updatedRev.Lines[1].Description);

        Assert.Equal("Thép hình & tấm", updatedRev.Lines[2].Category);
        Assert.Equal("2010x9640x16mm", updatedRev.Lines[2].Spec);
        Assert.Equal("Tiêu chuẩn ASTM A515 Gr.70", updatedRev.Lines[2].Description);

        Assert.Equal("Nhóm tự nhập", updatedRev.Lines[3].Category);
        Assert.Equal("Quy cách tự nhập", updatedRev.Lines[3].Spec);
        Assert.Equal("Diễn giải tự nhập", updatedRev.Lines[3].Description);

        Assert.Null(updatedRev.Lines[4].Category);
        Assert.Null(updatedRev.Lines[4].Spec);
        Assert.Equal("Vận chuyển từ xưởng đến công trường", updatedRev.Lines[4].Description);

        await _planService.SubmitRevisionAsync(approvedPlan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(approvedPlan.Code, rev.Id);
        await _planService.ApproveRevisionL2Async(approvedPlan.Code, rev.Id);

        var reloaded = (await _planService.GetByCodeAsync(approvedPlan.Code))!;
        Assert.Equal(5, reloaded.Lines.Count);

        var liveCleared = reloaded.Lines[0];
        Assert.Equal(existingKeepMatLineId, liveCleared.Id);
        Assert.Null(liveCleared.Category);
        Assert.Null(liveCleared.Spec);
        Assert.Null(liveCleared.Description);

        var liveSwitched = reloaded.Lines[1];
        Assert.Equal(existingSwitchMatLineId, liveSwitched.Id);
        Assert.Equal("Thép hình & tấm", liveSwitched.Category);
        Assert.Equal("DN80 SCH40 L=6m", liveSwitched.Spec);
        Assert.Null(liveSwitched.Description);

        var liveAddedAuto = reloaded.Lines[2];
        Assert.Equal("Thép hình & tấm", liveAddedAuto.Category);
        Assert.Equal("2010x9640x16mm", liveAddedAuto.Spec);
        Assert.Equal("Tiêu chuẩn ASTM A515 Gr.70", liveAddedAuto.Description);

        var liveAddedExplicit = reloaded.Lines[3];
        Assert.Equal("Nhóm tự nhập", liveAddedExplicit.Category);
        Assert.Equal("Quy cách tự nhập", liveAddedExplicit.Spec);
        Assert.Equal("Diễn giải tự nhập", liveAddedExplicit.Description);

        var liveAddedService = reloaded.Lines[4];
        Assert.Null(liveAddedService.Category);
        Assert.Null(liveAddedService.Spec);
        Assert.Equal("Vận chuyển từ xưởng đến công trường", liveAddedService.Description);
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }
}
