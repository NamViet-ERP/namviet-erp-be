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
            },
            new Material
            {
                MaterialCode = "MAT-STEEL-STD",
                MaterialName = "Thép hình H200",
                Unit = "cây",
                CategoryId = 2,
                TechnicalSpec = "  H200x200x8x12 L=12m  ",
                GeneralTechnicalSpec = null,
                QualityStandard = "  JIS G3101 SS400  ",
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "MAT-ALL-SPECS",
                MaterialName = "Van cổng ty nổi",
                Unit = "cái",
                CategoryId = 1,
                TechnicalSpec = "  DN150 PN16  ",
                GeneralTechnicalSpec = "  Van cổng ty nổi mặt bích  ",
                QualityStandard = "  BS 5163 / ISO 5752  ",
                IsActive = true,
            },
            new Material
            {
                MaterialCode = "MAT-GEN-CONTAINS-QUAL",
                MaterialName = "Van một chiều lá lật",
                Unit = "cái",
                CategoryId = 1,
                TechnicalSpec = "  DN200 PN16  ",
                GeneralTechnicalSpec = "  Thân gang cầu theo tiêu chuẩn tcvn 4089-85  ",
                QualityStandard = "  TCVN 4089-85  ",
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
                // 2) Material with only GeneralTechnicalSpec, fields omitted -> Spec = null, Description = GeneralTechnicalSpec
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-GEN-ONLY",
                    ProductName: "Van bướm tay gạt",
                    Unit: "cái",
                    Quantity: 2m,
                    BudgetUnitPrice: 500_000m),
                // 3) Material with TechnicalSpec + QualityStandard (no GeneralTechnicalSpec) -> Spec = TechnicalSpec, Description = QualityStandard
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-STEEL-STD",
                    ProductName: "Thép hình H200",
                    Unit: "cây",
                    Quantity: 3m,
                    BudgetUnitPrice: 2_500_000m),
                // 4) Material with TechnicalSpec + GeneralTechnicalSpec + QualityStandard -> Description = "GeneralTechnicalSpec · QualityStandard"
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-ALL-SPECS",
                    ProductName: "Van cổng ty nổi",
                    Unit: "cái",
                    Quantity: 2m,
                    BudgetUnitPrice: 1_800_000m),
                // 5) Material where GeneralTechnicalSpec already contains QualityStandard -> no duplication
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-GEN-CONTAINS-QUAL",
                    ProductName: "Van một chiều lá lật",
                    Unit: "cái",
                    Quantity: 2m,
                    BudgetUnitPrice: 1_500_000m),
                // 6) Material with explicit caller values -> preserved untouched (trimmed)
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-BOTH",
                    ProductName: "Thép tấm A515",
                    Unit: "tấm",
                    Quantity: 1m,
                    Category: "  Danh mục riêng  ",
                    Spec: "  Quy cách riêng  ",
                    BudgetUnitPrice: 1_000_000m,
                    Description: "  Diễn giải riêng  ",
                    MaterialGroup: "  Nhóm riêng  "),
                // 7) ServiceExpenseItem with Description omitted -> Description from ServiceExpenseItem.Description
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "DV-VC-01",
                    ProductName: "Vận chuyển thiết bị",
                    Unit: "Chuyến",
                    Quantity: 1m,
                    LineType: PurchasePlanLineTypes.Service,
                    BudgetUnitPrice: 2_000_000m),
            ]));

        Assert.Equal(kind, created.Kind);
        Assert.Equal(7, created.Lines.Count);

        var bothAuto = created.Lines[0];
        Assert.Equal("Vật tư cơ khí", bothAuto.Category);
        Assert.Equal("Thép hình & tấm", bothAuto.MaterialGroup);
        Assert.Equal("2010x9640x16mm", bothAuto.Spec);
        Assert.Equal("Tiêu chuẩn ASTM A515 Gr.70", bothAuto.Description);

        var genOnlyAuto = created.Lines[1];
        Assert.Equal("Vật tư cơ khí", genOnlyAuto.Category);
        Assert.Null(genOnlyAuto.MaterialGroup);
        Assert.Null(genOnlyAuto.Spec);
        Assert.Equal("DN100 PN16 thân gang đĩa inox", genOnlyAuto.Description);

        var steelStdAuto = created.Lines[2];
        Assert.Equal("Vật tư cơ khí", steelStdAuto.Category);
        Assert.Equal("Thép hình & tấm", steelStdAuto.MaterialGroup);
        Assert.Equal("H200x200x8x12 L=12m", steelStdAuto.Spec);
        Assert.Equal("JIS G3101 SS400", steelStdAuto.Description);

        var allSpecsAuto = created.Lines[3];
        Assert.Equal("Vật tư cơ khí", allSpecsAuto.Category);
        Assert.Null(allSpecsAuto.MaterialGroup);
        Assert.Equal("DN150 PN16", allSpecsAuto.Spec);
        Assert.Equal("Van cổng ty nổi mặt bích · BS 5163 / ISO 5752", allSpecsAuto.Description);

        var genContainsQualAuto = created.Lines[4];
        Assert.Equal("DN200 PN16", genContainsQualAuto.Spec);
        Assert.Equal("Thân gang cầu theo tiêu chuẩn tcvn 4089-85", genContainsQualAuto.Description);

        var explicitLine = created.Lines[5];
        Assert.Equal("Danh mục riêng", explicitLine.Category);
        Assert.Equal("Nhóm riêng", explicitLine.MaterialGroup);
        Assert.Equal("Quy cách riêng", explicitLine.Spec);
        Assert.Equal("Diễn giải riêng", explicitLine.Description);

        var serviceLine = created.Lines[6];
        Assert.Null(serviceLine.Category);
        Assert.Null(serviceLine.MaterialGroup);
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
                new CreatePurchasePlanLineRequest(
                    MaterialCode: "MAT-GEN-ONLY",
                    ProductName: "Van bướm tay gạt",
                    Unit: "cái",
                    Quantity: 1m,
                    BudgetUnitPrice: 500_000m),
            ]));

        Assert.Equal("Vật tư cơ khí", created.Lines[0].Category);
        Assert.Equal("Thép hình & tấm", created.Lines[0].MaterialGroup);
        Assert.Null(created.Lines[1].Spec);
        Assert.Equal("DN100 PN16 thân gang đĩa inox", created.Lines[1].Description);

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
                        BudgetUnitPrice: 1_000_000m,
                        Description: null,
                        MaterialGroup: "   "),
                    new CreatePurchasePlanLineRequest(
                        MaterialCode: "MAT-GEN-ONLY",
                        ProductName: "Van bướm tay gạt",
                        Unit: "cái",
                        Quantity: 1m,
                        Category: null,
                        Spec: null,
                        BudgetUnitPrice: 500_000m,
                        Description: "   ",
                        MaterialGroup: null),
                ])))!;

        Assert.Null(updated.Lines[0].Category);
        Assert.Null(updated.Lines[0].MaterialGroup);
        Assert.Null(updated.Lines[0].Spec);
        Assert.Null(updated.Lines[0].Description);
        Assert.Null(updated.Lines[1].Spec);
        Assert.Null(updated.Lines[1].Description);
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
                    Category: "Danh mục Excel",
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
                    Description: "Diễn giải Excel",
                    MaterialGroup: "Nhóm Excel"),
                new PurchasePlanImportLinePreviewDto(
                    RowNumber: 4,
                    LineNo: 3,
                    SystemName: null,
                    Category: null,
                    MaterialCode: "MAT-GEN-ONLY",
                    ProductName: "Van bướm tay gạt",
                    Spec: null,
                    Unit: "cái",
                    Quantity: 2m,
                    KgPerUnit: null,
                    LineNote: null,
                    PurchaseStatus: null,
                    StatusNote: null,
                    BudgetUnitPrice: 500_000m,
                    BudgetAmount: 1_000_000m,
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
                    RowNumber: 5,
                    LineNo: 4,
                    SystemName: null,
                    Category: null,
                    MaterialCode: "MAT-STEEL-STD",
                    ProductName: "Thép hình H200",
                    Spec: null,
                    Unit: "cây",
                    Quantity: 2m,
                    KgPerUnit: null,
                    LineNote: null,
                    PurchaseStatus: null,
                    StatusNote: null,
                    BudgetUnitPrice: 2_500_000m,
                    BudgetAmount: 5_000_000m,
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
                    RowNumber: 6,
                    LineNo: 5,
                    SystemName: null,
                    Category: null,
                    MaterialCode: "MAT-ALL-SPECS",
                    ProductName: "Van cổng ty nổi",
                    Spec: null,
                    Unit: "cái",
                    Quantity: 1m,
                    KgPerUnit: null,
                    LineNote: null,
                    PurchaseStatus: null,
                    StatusNote: null,
                    BudgetUnitPrice: 1_800_000m,
                    BudgetAmount: 1_800_000m,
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
            ]));

        Assert.Equal(5, imported.Lines.Count);

        var line1 = imported.Lines[0];
        Assert.Equal("Vật tư cơ khí", line1.Category);
        Assert.Equal("Thép hình & tấm", line1.MaterialGroup);
        Assert.Equal("2010x9640x16mm", line1.Spec);
        Assert.Equal("Tiêu chuẩn ASTM A515 Gr.70", line1.Description);

        var line2 = imported.Lines[1];
        Assert.Equal("Danh mục Excel", line2.Category);
        Assert.Equal("Nhóm Excel", line2.MaterialGroup);
        Assert.Equal("Quy cách Excel", line2.Spec);
        Assert.Equal("Diễn giải Excel", line2.Description);

        var line3 = imported.Lines[2];
        Assert.Equal("Vật tư cơ khí", line3.Category);
        Assert.Null(line3.MaterialGroup);
        Assert.Null(line3.Spec);
        Assert.Equal("DN100 PN16 thân gang đĩa inox", line3.Description);

        var line4 = imported.Lines[3];
        Assert.Equal("Vật tư cơ khí", line4.Category);
        Assert.Equal("Thép hình & tấm", line4.MaterialGroup);
        Assert.Equal("H200x200x8x12 L=12m", line4.Spec);
        Assert.Equal("JIS G3101 SS400", line4.Description);

        var line5 = imported.Lines[4];
        Assert.Equal("Vật tư cơ khí", line5.Category);
        Assert.Null(line5.MaterialGroup);
        Assert.Equal("DN150 PN16", line5.Spec);
        Assert.Equal("Van cổng ty nổi mặt bích · BS 5163 / ISO 5752", line5.Description);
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
        Assert.Null(created.Lines[1].Spec);
        Assert.Equal("DN100 PN16 thân gang đĩa inox", created.Lines[1].Description);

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
                    // Existing line with unchanged MaterialCode where caller explicitly cleared Category/MaterialGroup/Spec/Description -> stays null
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: existingKeepMatLineId,
                        MaterialCode: "MAT-BOTH",
                        ProductName: "Thép tấm A515",
                        Unit: "tấm",
                        Quantity: 5m,
                        Category: null,
                        Spec: null,
                        Description: null,
                        BudgetUnitPrice: 1_000_000m,
                        MaterialGroup: null),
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
                        BudgetUnitPrice: 300_000m,
                        MaterialGroup: null),
                    // Newly added material line (PlanLineId = null) with omitted fields -> falls back to catalog
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: null,
                        MaterialCode: "MAT-BOTH",
                        ProductName: "Thép tấm A515",
                        Unit: "tấm",
                        Quantity: 2m,
                        BudgetUnitPrice: 1_000_000m),
                    // Newly added MAT-GEN-ONLY line -> Spec = null, Description = GeneralTechnicalSpec
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: null,
                        MaterialCode: "MAT-GEN-ONLY",
                        ProductName: "Van bướm tay gạt",
                        Unit: "cái",
                        Quantity: 2m,
                        BudgetUnitPrice: 500_000m),
                    // Newly added MAT-STEEL-STD line -> Spec = TechnicalSpec, Description = QualityStandard
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: null,
                        MaterialCode: "MAT-STEEL-STD",
                        ProductName: "Thép hình H200",
                        Unit: "cây",
                        Quantity: 2m,
                        BudgetUnitPrice: 2_500_000m),
                    // Newly added MAT-ALL-SPECS line -> Spec = TechnicalSpec, Description = GeneralTechnicalSpec · QualityStandard
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: null,
                        MaterialCode: "MAT-ALL-SPECS",
                        ProductName: "Van cổng ty nổi",
                        Unit: "cái",
                        Quantity: 1m,
                        BudgetUnitPrice: 1_800_000m),
                    // Newly added material line with explicit values -> preserved untouched
                    new UpdatePurchasePlanRevisionLineRequest(
                        PlanLineId: null,
                        MaterialCode: "MAT-BOTH",
                        ProductName: "Thép tấm A515",
                        Unit: "tấm",
                        Quantity: 1m,
                        Category: "Danh mục tự nhập",
                        Spec: "Quy cách tự nhập",
                        Description: "Diễn giải tự nhập",
                        BudgetUnitPrice: 1_000_000m,
                        MaterialGroup: "Nhóm tự nhập"),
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

        Assert.Equal(8, updatedRev.Lines.Count);
        Assert.Null(updatedRev.Lines[0].Category);
        Assert.Null(updatedRev.Lines[0].MaterialGroup);
        Assert.Null(updatedRev.Lines[0].Spec);
        Assert.Null(updatedRev.Lines[0].Description);

        Assert.Equal("Vật tư cơ khí", updatedRev.Lines[1].Category);
        Assert.Equal("Thép hình & tấm", updatedRev.Lines[1].MaterialGroup);
        Assert.Equal("DN80 SCH40 L=6m", updatedRev.Lines[1].Spec);
        Assert.Null(updatedRev.Lines[1].Description);

        Assert.Equal("Vật tư cơ khí", updatedRev.Lines[2].Category);
        Assert.Equal("Thép hình & tấm", updatedRev.Lines[2].MaterialGroup);
        Assert.Equal("2010x9640x16mm", updatedRev.Lines[2].Spec);
        Assert.Equal("Tiêu chuẩn ASTM A515 Gr.70", updatedRev.Lines[2].Description);

        Assert.Equal("Vật tư cơ khí", updatedRev.Lines[3].Category);
        Assert.Null(updatedRev.Lines[3].MaterialGroup);
        Assert.Null(updatedRev.Lines[3].Spec);
        Assert.Equal("DN100 PN16 thân gang đĩa inox", updatedRev.Lines[3].Description);

        Assert.Equal("Vật tư cơ khí", updatedRev.Lines[4].Category);
        Assert.Equal("Thép hình & tấm", updatedRev.Lines[4].MaterialGroup);
        Assert.Equal("H200x200x8x12 L=12m", updatedRev.Lines[4].Spec);
        Assert.Equal("JIS G3101 SS400", updatedRev.Lines[4].Description);

        Assert.Equal("Vật tư cơ khí", updatedRev.Lines[5].Category);
        Assert.Null(updatedRev.Lines[5].MaterialGroup);
        Assert.Equal("DN150 PN16", updatedRev.Lines[5].Spec);
        Assert.Equal("Van cổng ty nổi mặt bích · BS 5163 / ISO 5752", updatedRev.Lines[5].Description);

        Assert.Equal("Danh mục tự nhập", updatedRev.Lines[6].Category);
        Assert.Equal("Nhóm tự nhập", updatedRev.Lines[6].MaterialGroup);
        Assert.Equal("Quy cách tự nhập", updatedRev.Lines[6].Spec);
        Assert.Equal("Diễn giải tự nhập", updatedRev.Lines[6].Description);

        Assert.Null(updatedRev.Lines[7].Category);
        Assert.Null(updatedRev.Lines[7].MaterialGroup);
        Assert.Null(updatedRev.Lines[7].Spec);
        Assert.Equal("Vận chuyển từ xưởng đến công trường", updatedRev.Lines[7].Description);

        await _planService.SubmitRevisionAsync(approvedPlan.Code, rev.Id);
        await _planService.ApproveRevisionL1Async(approvedPlan.Code, rev.Id);
        await _planService.ApproveRevisionL2Async(approvedPlan.Code, rev.Id);

        var reloaded = (await _planService.GetByCodeAsync(approvedPlan.Code))!;
        Assert.Equal(8, reloaded.Lines.Count);

        var liveCleared = reloaded.Lines[0];
        Assert.Equal(existingKeepMatLineId, liveCleared.Id);
        Assert.Null(liveCleared.Category);
        Assert.Null(liveCleared.MaterialGroup);
        Assert.Null(liveCleared.Spec);
        Assert.Null(liveCleared.Description);

        var liveSwitched = reloaded.Lines[1];
        Assert.Equal(existingSwitchMatLineId, liveSwitched.Id);
        Assert.Equal("Vật tư cơ khí", liveSwitched.Category);
        Assert.Equal("Thép hình & tấm", liveSwitched.MaterialGroup);
        Assert.Equal("DN80 SCH40 L=6m", liveSwitched.Spec);
        Assert.Null(liveSwitched.Description);

        var liveAddedAuto = reloaded.Lines[2];
        Assert.Equal("Vật tư cơ khí", liveAddedAuto.Category);
        Assert.Equal("Thép hình & tấm", liveAddedAuto.MaterialGroup);
        Assert.Equal("2010x9640x16mm", liveAddedAuto.Spec);
        Assert.Equal("Tiêu chuẩn ASTM A515 Gr.70", liveAddedAuto.Description);

        var liveAddedGenOnly = reloaded.Lines[3];
        Assert.Equal("Vật tư cơ khí", liveAddedGenOnly.Category);
        Assert.Null(liveAddedGenOnly.MaterialGroup);
        Assert.Null(liveAddedGenOnly.Spec);
        Assert.Equal("DN100 PN16 thân gang đĩa inox", liveAddedGenOnly.Description);

        var liveAddedSteelStd = reloaded.Lines[4];
        Assert.Equal("Vật tư cơ khí", liveAddedSteelStd.Category);
        Assert.Equal("Thép hình & tấm", liveAddedSteelStd.MaterialGroup);
        Assert.Equal("H200x200x8x12 L=12m", liveAddedSteelStd.Spec);
        Assert.Equal("JIS G3101 SS400", liveAddedSteelStd.Description);

        var liveAddedAllSpecs = reloaded.Lines[5];
        Assert.Equal("Vật tư cơ khí", liveAddedAllSpecs.Category);
        Assert.Null(liveAddedAllSpecs.MaterialGroup);
        Assert.Equal("DN150 PN16", liveAddedAllSpecs.Spec);
        Assert.Equal("Van cổng ty nổi mặt bích · BS 5163 / ISO 5752", liveAddedAllSpecs.Description);

        var liveAddedExplicit = reloaded.Lines[6];
        Assert.Equal("Danh mục tự nhập", liveAddedExplicit.Category);
        Assert.Equal("Nhóm tự nhập", liveAddedExplicit.MaterialGroup);
        Assert.Equal("Quy cách tự nhập", liveAddedExplicit.Spec);
        Assert.Equal("Diễn giải tự nhập", liveAddedExplicit.Description);

        var liveAddedService = reloaded.Lines[7];
        Assert.Null(liveAddedService.Category);
        Assert.Null(liveAddedService.MaterialGroup);
        Assert.Null(liveAddedService.Spec);
        Assert.Equal("Vận chuyển từ xưởng đến công trường", liveAddedService.Description);
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }
}
