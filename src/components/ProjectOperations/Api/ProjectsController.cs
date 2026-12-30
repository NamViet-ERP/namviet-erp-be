using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Mappers.Wms;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Domain.Services;
using NamViet.ERP.Modules.Warehouse.Domain.SupplierEvaluation;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using Microsoft.AspNetCore.Identity;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Hr.Infrastructure.Persistence;
using NamViet.ERP.Modules.Hr.Domain.Entities;
using System.Text.Json;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.SharedKernel.Time;

namespace NamViet.ERP.Api.Controllers;

[ApiController]
[Route("api/warehouse/projects")]
[Authorize]
public class ProjectsController(
    WarehouseDbContext db,
    IInventoryDomainService inventory,
    IProjectBudgetService projectBudget,
    IValidator<CreateProjectRequest> createValidator,
    IValidator<UpdateProjectRequest> updateValidator,
    ICurrentUser? currentUser = null,
    IMaterialSortOrderService? materialSortOrder = null) : ControllerBase
{
    private IMaterialSortOrderService SortOrderService =>
        materialSortOrder ?? new MaterialSortOrderService(db, currentUser);
    private static IReadOnlyList<ProjectWarehouseKeeperDto> NormalizeKeepers(
        IReadOnlyList<ProjectWarehouseKeeperDto>? keepers) =>
        (keepers ?? [])
            .Where(k => k.UserId != Guid.Empty)
            .GroupBy(k => k.UserId)
            .Select(g =>
            {
                var first = g.First();
                var name = string.IsNullOrWhiteSpace(first.DisplayName)
                    ? first.UserId.ToString()
                    : first.DisplayName.Trim();
                return new ProjectWarehouseKeeperDto(g.Key, name);
            })
            .ToList();

    private async Task ReplaceKeepersAsync(
        string projectCode,
        IReadOnlyList<ProjectWarehouseKeeperDto>? keepers,
        CancellationToken ct)
    {
        var normalized = NormalizeKeepers(keepers);
        var existing = await db.ProjectWarehouseKeepers
            .Where(k => k.ProjectCode == projectCode)
            .ToListAsync(ct);
        db.ProjectWarehouseKeepers.RemoveRange(existing);
        if (normalized.Count == 0) return;

        db.ProjectWarehouseKeepers.AddRange(normalized.Select(k => new ProjectWarehouseKeeper
        {
            ProjectCode = projectCode,
            UserId = k.UserId,
            DisplayName = k.DisplayName,
        }));
    }

    private async Task EnsureProjectWarehouseAsync(string projectCode, string projectName, CancellationToken ct)
    {
        var existingWarehouse = await db.WmsWarehouses
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(w => w.Id == projectCode || w.Code == projectCode, ct);

        if (existingWarehouse != null)
        {
            if (existingWarehouse.DeletedAt != null)
            {
                existingWarehouse.DeletedAt = null;
                existingWarehouse.Name = string.IsNullOrWhiteSpace(projectName) ? projectCode : projectName;
                existingWarehouse.Status = "active";
                existingWarehouse.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            return;
        }

        db.WmsWarehouses.Add(new WmsWarehouse
        {
            Id = projectCode,
            Code = projectCode,
            Name = string.IsNullOrWhiteSpace(projectName) ? projectCode : projectName,
            Group = "Kho dự án",
            Address = "",
            Branch = "",
            Manager = "",
            Status = "active",
        });
        await db.SaveChangesAsync(ct);
    }

    private static readonly HashSet<string> SystemRoleAccountNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Kho hàng", "Kho hang", "Khohang", "Thủ kho", "Thu kho", "Thukho",
        "Warehouse", "Warehouse Keeper", "Warehouse_Keeper", "WarehouseKeeper",
        "Cung ứng", "Cung ung", "Cungung", "Procurement", "Procurement Lead", "Procurement Boss", "Procurement_Lead", "Procurement_Boss", "ProcurementLead", "ProcurementBoss",
        "Kế toán", "Ke toan", "Ketoan", "Accountant",
        "Admin", "Administrator", "Hệ thống", "He thong", "Hethong", "System", "Quản trị viên", "Quan tri vien", "Quantrivien",
        "Ban giám đốc", "Ban Giam Doc", "Bangiamdoc", "BOD",
        "Nhân viên", "Nhan vien", "Nhanvien", "Staff"
    };

    public static bool IsSystemRoleAccount(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return true;
        var trimmed = name.Trim();
        if (SystemRoleAccountNames.Contains(trimmed)) return true;

        var normalized = trimmed.Replace(" ", "").Replace(".", "").Replace("_", "").Replace("-", "");
        if (SystemRoleAccountNames.Contains(normalized)) return true;

        var emailPrefix = trimmed.Split('@')[0].Replace(".", "").Replace("_", "").Replace("-", "").Trim();
        if (SystemRoleAccountNames.Contains(emailPrefix)) return true;

        return false;
    }

    [HttpGet]
    [RequireAnyPermission("wms.projects.view:all", "wms.warehouse_projects.view", "purchasing.plans.create", "purchasing.plans.view", "wms.exports.create", "wms.exports.update", "wms.imports.create", "wms.imports.update", "wms.transfers.create", "wms.export_returns.create")]
    public async Task<ActionResult<PagedResult<ProjectDto>>> GetAll(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null, [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        (page, pageSize) = Paging.Normalize(page, pageSize);
        var query = db.Projects.AsQueryable();
        if (currentUser != null
            && !currentUser.HasPermission("wms.projects.view:all")
            && !currentUser.HasPermission("wms.warehouse_projects.view")
            && !currentUser.HasPermission("purchasing.plans.create")
            && !currentUser.HasPermission("purchasing.plans.view"))
        {
            var access = new ProjectWarehouseAccessService(db, currentUser);
            if (!access.IsUnrestricted)
            {
                var scopedCodes = await access.GetScopedProjectCodesOrNullAsync(ct);
                if (scopedCodes is not null)
                    query = query.Where(p => scopedCodes.Contains(p.ProjectCode));
            }
        }
        var q = VietnameseTextSearch.Fold(search);
        if (q.Length > 0)
        {
            query = query.Where(p =>
                VietnameseTextSearch.Fold(p.ProjectName).Contains(q)
                || VietnameseTextSearch.Fold(p.ProjectCode).Contains(q));
        }
        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<ProjectStatus>(status, out var s))
            query = query.Where(p => p.Status == s);

        var total = await query.CountAsync(ct);
        var pageProjects = await query
            .OrderByDescending(p => p.CreatedAt)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(ct);

        var items = await MapProjectsWithStockAsync(pageProjects, ct);

        return Ok(PagedResult<ProjectDto>.Create(items, total, page, pageSize));
    }

    [HttpGet("template-excel")]
    [RequirePermission("wms.projects.view:all")]
    public IActionResult DownloadExcelTemplate(
        [FromServices] IProjectImportExcelService importService) =>
        File(
            importService.BuildExcelTemplate(),
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "Mau_Nhap_DuAn.xlsx");

    [HttpPost("preview-excel")]
    [RequirePermission("wms.projects.create")]
    public async Task<ActionResult<ProjectImportPreviewResponseDto>> PreviewExcel(
        [FromServices] IProjectImportExcelService importService,
        IFormFile file,
        [FromQuery] string? sheetName = null,
        CancellationToken ct = default)
    {
        if (file == null || file.Length == 0)
            return BadRequest("Vui lòng chọn file Excel danh sách dự án.");

        await using var stream = file.OpenReadStream();
        return Ok(await importService.PreviewExcelAsync(stream, sheetName, ct));
    }

    [HttpPost("import-excel")]
    [RequirePermission("wms.projects.create")]
    public async Task<ActionResult<ProjectImportResultDto>> ImportExcel(
        [FromServices] IProjectImportExcelService importService,
        IFormFile file,
        [FromQuery] string? sheetName = null,
        [FromQuery] bool overwriteExisting = false,
        CancellationToken ct = default)
    {
        if (file == null || file.Length == 0)
            return BadRequest("Vui lòng chọn file Excel danh sách dự án.");

        await using var stream = file.OpenReadStream();
        return Ok(await importService.ImportExcelAsync(stream, sheetName, overwriteExisting, ct));
    }

    /// <summary>Danh sách nhân sự công ty gợi ý cho PIC / Quản lý và Thành viên SC của dự án (loại trừ tài khoản hệ thống/vai trò).</summary>
    [HttpGet("personnel")]
    [RequireAnyPermission("wms.projects.view:all", "purchasing.plans.create", "purchasing.plans.view")]
    public async Task<ActionResult<IReadOnlyList<ProjectPersonnelDto>>> GetPersonnel(
        [FromServices] UserManager<ApplicationUser> userManager,
        [FromServices] HrDbContext hrDb,
        CancellationToken ct = default)
    {
        var users = await userManager.Users
            .AsNoTracking()
            .Where(u => u.DeletedAt == null && u.IsActive)
            .Select(u => new { u.Id, u.Name, u.EmployeeCode, u.Email })
            .ToListAsync(ct);

        var employees = await hrDb.Employees
            .AsNoTracking()
            .Where(e => e.DeletedAt == null && e.Status != EmployeeStatus.Resigned)
            .Select(e => new { e.Id, e.UserId, e.FullName, e.Code, e.Email })
            .ToListAsync(ct);

        var result = new List<ProjectPersonnelDto>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var u in users)
        {
            var displayName = !string.IsNullOrWhiteSpace(u.Name) ? u.Name.Trim() : (u.Email ?? u.EmployeeCode ?? u.Id.ToString());
            if (IsSystemRoleAccount(displayName) || IsSystemRoleAccount(u.Name) || IsSystemRoleAccount(u.EmployeeCode) || IsSystemRoleAccount(u.Email))
            {
                continue;
            }
            if (seenNames.Add(displayName))
            {
                result.Add(new ProjectPersonnelDto(u.Id, displayName, u.EmployeeCode, u.Email));
            }
        }

        foreach (var emp in employees)
        {
            var displayName = emp.FullName.Trim();
            if (IsSystemRoleAccount(displayName) || IsSystemRoleAccount(emp.Code) || IsSystemRoleAccount(emp.Email))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(displayName) && seenNames.Add(displayName))
            {
                result.Add(new ProjectPersonnelDto(emp.UserId, displayName, emp.Code, emp.Email));
            }
        }

        return Ok(result.OrderBy(p => p.Name).ToList());
    }

    /// <summary>Sinh mã dự án tuần tự tự tăng theo năm: DA-{year}-001, DA-{year}-002...</summary>
    [HttpGet("next-code")]
    [RequirePermission("wms.projects.view:all")]
    public async Task<ActionResult<NextProjectCodeResponse>> GetNextCode(
        [FromQuery] int? year,
        CancellationToken ct = default)
    {
        var targetYear = year.GetValueOrDefault(DateTime.UtcNow.Year);
        var prefix = $"DA-{targetYear}-";

        var existingProjectCodes = await db.Projects
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(p => p.ProjectCode.StartsWith(prefix))
            .Select(p => p.ProjectCode)
            .ToListAsync(ct);

        var existingWarehouseCodes = await db.WmsWarehouses
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(w => w.Code.StartsWith(prefix) || w.Id.StartsWith(prefix))
            .Select(w => new { w.Code, w.Id })
            .ToListAsync(ct);

        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var code in existingProjectCodes)
        {
            if (!string.IsNullOrWhiteSpace(code))
                used.Add(code.Trim().ToUpperInvariant());
        }

        foreach (var w in existingWarehouseCodes)
        {
            if (!string.IsNullOrWhiteSpace(w.Code))
                used.Add(w.Code.Trim().ToUpperInvariant());
            if (!string.IsNullOrWhiteSpace(w.Id))
                used.Add(w.Id.Trim().ToUpperInvariant());
        }

        var n = 1;
        while (used.Contains($"{prefix}{n:D3}"))
        {
            n++;
        }

        return Ok(new NextProjectCodeResponse($"{prefix}{n:D3}"));
    }

    [HttpGet("{code}")]
    [RequireAnyPermission("wms.projects.view:all", "wms.warehouse_projects.view", "purchasing.plans.create", "purchasing.plans.view")]
    public async Task<ActionResult<ProjectDto>> GetById(string code, CancellationToken ct)
    {
        var p = await db.Projects.FirstOrDefaultAsync(x => x.ProjectCode == code, ct);
        if (p is null) return NotFound();
        var items = await MapProjectsWithStockAsync([p], ct);
        return Ok(items[0]);
    }

    [HttpGet("{code}/cost-breakdown")]
    [HttpGet("/api/projects/{code}/cost-breakdown")]
    [RequireAnyPermission("wms.projects.view:all", "purchasing.plans.view")]
    public async Task<ActionResult<ProjectCostBreakdownDto>> GetCostBreakdown(string code, CancellationToken ct)
    {
        if (!CanViewPrices())
            return Forbid();
        var exists = await db.Projects.AsNoTracking().AnyAsync(x => x.ProjectCode == code, ct);
        if (!exists) return NotFound();
        return Ok(await projectBudget.GetProjectCostBreakdownAsync(code, ct));
    }

    [HttpGet("{code}/inventory")]
    [RequireAnyPermission("wms.projects.view:all", "wms.warehouse_projects.view", "wms.exports.create", "wms.exports.update", "wms.imports.create", "wms.imports.update", "wms.transfers.create", "wms.export_returns.create", "wms.defects.create", "wms.stocktakes.create")]
    public async Task<ActionResult<List<ProjectInventoryDto>>> GetInventory(string code, CancellationToken ct)
    {
        if (currentUser != null
            && !currentUser.HasPermission("wms.projects.view:all")
            && !currentUser.HasPermission("wms.warehouse_projects.view"))
        {
            var access = new ProjectWarehouseAccessService(db, currentUser);
            if (!access.IsUnrestricted)
                await access.EnsureCanOperateOnProjectAsync(code, ct);
        }

        var pendingHl = await inventory.GetPendingStockDefectQtyByMaterialAsync(code, null, ct);
        var issued = await SumIssuedToSiteByMaterialAsync(code, ct);
        var (estimatedByMaterial, plannedByMaterial, materialFallbacks) =
            await LoadProjectEstimateAndPlanQuantitiesAsync(code, ct);
        var items = await db.ProjectInventories
            .Include(pi => pi.Material)
            .Where(pi => pi.ProjectCode == code)
            .Select(pi => new ProjectInventoryDto(
                pi.ProjectCode, pi.MaterialCode,
                pi.Material != null ? pi.Material.MaterialName : pi.MaterialCode,
                pi.Material != null ? pi.Material.Unit : string.Empty,
                pi.PlannedImportQty, pi.PlannedExportQty,
                pi.ActualImportQty, pi.ActualExportQty,
                pi.ActualImportQty - pi.ActualExportQty,
                (pi.ActualImportQty - pi.ActualExportQty) + pi.PlannedImportQty,
                pi.ReservedQty,
                pi.MinStockQty,
                0m, 0m, 0m, 0m, 0m, 0m))
            .ToListAsync(ct);

        var known = new HashSet<string>(
            items.Select(i => i.MaterialCode.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var extraCodes = issued.FromPo.Keys
            .Concat(issued.FromGeneral.Keys)
            .Concat(estimatedByMaterial.Keys)
            .Concat(plannedByMaterial.Keys)
            .Select(c => c.Trim())
            .Where(c => c.Length > 0 && !known.Contains(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (extraCodes.Count > 0)
        {
            var extraCodesUpper = extraCodes
                .Select(c => c.ToUpperInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var materials = await db.Materials.AsNoTracking()
                .Where(m => extraCodesUpper.Contains(m.MaterialCode.ToUpper()))
                .ToListAsync(ct);
            var materialsByCode = materials
                .GroupBy(m => m.MaterialCode.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            foreach (var materialCode in extraCodes)
            {
                materialsByCode.TryGetValue(materialCode, out var material);
                materialFallbacks.TryGetValue(materialCode, out var fallback);
                var resolvedCode = material?.MaterialCode ?? materialCode;
                var resolvedName = material is not null
                    ? material.MaterialName
                    : (!string.IsNullOrWhiteSpace(fallback.Name) ? fallback.Name : resolvedCode);
                var resolvedUnit = material is not null
                    ? material.Unit
                    : (!string.IsNullOrWhiteSpace(fallback.Unit) ? fallback.Unit : string.Empty);

                items.Add(new ProjectInventoryDto(
                    code,
                    resolvedCode,
                    resolvedName,
                    resolvedUnit,
                    0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m, 0m));
            }
        }

        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);
        var result = items.Select(pi =>
        {
            var lookupCode = pi.MaterialCode.Trim();
            var est = estimatedByMaterial.GetValueOrDefault(lookupCode);
            var plan = plannedByMaterial.GetValueOrDefault(lookupCode);
            var remaining = est > 0m ? Math.Max(0m, est - pi.ActualImportQty) : 0m;

            return pi with
            {
                PendingDefectQty = pendingHl.GetValueOrDefault(pi.MaterialCode),
                IssuedFromPoQty = issued.FromPo.GetValueOrDefault(pi.MaterialCode),
                IssuedFromGeneralQty = issued.FromGeneral.GetValueOrDefault(pi.MaterialCode),
                EstimatedQty = est,
                PlannedPurchaseQty = plan,
                RemainingToImportQty = remaining,
            };
        });

        return Ok(sortPlan.Sort(result, pi => pi.MaterialCode));
    }

    [HttpPatch("{code}/inventory/{materialCode}/min-stock")]
    [RequirePermission("wms.projects.update")]
    public async Task<IActionResult> UpdateInventoryMinStock(
        string code, string materialCode,
        [FromBody] UpdateProjectInventoryMinStockRequest request,
        CancellationToken ct)
    {
        if (request.MinStockQty < 0)
            return BadRequest("Tồn tối thiểu không được âm.");
        if (request.MinStockQty > PurchasingMoneyLimits.MaxMinStockQty)
            return BadRequest($"Tồn tối thiểu không được vượt {PurchasingMoneyLimits.MaxMinStockQty:N0}.");

        var row = await db.ProjectInventories
            .FirstOrDefaultAsync(pi => pi.ProjectCode == code && pi.MaterialCode == materialCode, ct);
        if (row is null) return NotFound();

        row.MinStockQty = request.MinStockQty;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpGet("{code}/ledger")]
    [RequireAnyPermission("wms.projects.view:all", "wms.warehouse_projects.view")]
    public async Task<ActionResult<List<ProjectLedgerEntryDto>>> GetLedger(string code, CancellationToken ct)
    {
        if (!await db.Projects.AnyAsync(p => p.ProjectCode == code, ct))
            return NotFound();

        var transactions = await db.WarehouseTransactions
            .AsNoTracking()
            .Include(t => t.Items)
            .Where(t =>
                (t.ProjectCode == code || t.BeneficiaryProjectCode == code)
                && (t.TransactionType == TransactionType.Import
                    || t.TransactionType == TransactionType.Export
                    || t.TransactionType == TransactionType.Transfer))
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(ct);

        var canViewPrices = CanViewPrices();
        var entries = transactions.Select(MapLedgerEntry).ToList();
        if (!canViewPrices)
            entries = entries.Select(entry => entry with { TotalValue = null }).ToList();
        return Ok(entries);
    }

    [HttpPost("{code}/close")]
    [RequirePermission("wms.projects.update")]
    public async Task<IActionResult> CloseProject(string code, CancellationToken ct)
    {
        var project = await db.Projects.FirstOrDefaultAsync(p => p.ProjectCode == code, ct);
        if (project is null) return NotFound();
        if (project.Status == ProjectStatus.Closed)
            return BadRequest("Dự án đã đóng kho.");

        // Kiểm tra các chứng từ chưa duyệt / còn nháp liên quan đến dự án
        var pendingTransactions = await db.WarehouseTransactions
            .AsNoTracking()
            .Where(t => (t.ProjectCode == code
                         || t.BeneficiaryProjectCode == code
                         || t.WarehouseId == code
                         || t.FromWarehouseId == code
                         || t.ToWarehouseId == code)
                        && (t.ApprovalStatus == ApprovalStatus.Draft || t.ApprovalStatus == ApprovalStatus.Pending))
            .Select(t => new { t.TicketCode, t.TransactionType, t.ApprovalStatus })
            .ToListAsync(ct);

        var pendingStocktakes = await db.Stocktakes
            .AsNoTracking()
            .Where(s => s.WarehouseId == code && s.Status != "completed" && s.Status != "approved")
            .Select(s => new { TicketCode = s.VoucherCode, Status = s.Status })
            .ToListAsync(ct);

        if (pendingTransactions.Count > 0 || pendingStocktakes.Count > 0)
        {
            var ticketList = new List<string>();
            foreach (var pt in pendingTransactions)
            {
                var typeName = pt.TransactionType switch
                {
                    TransactionType.Export => "Phiếu xuất kho",
                    TransactionType.Import => "Phiếu nhập kho",
                    TransactionType.Transfer => "Phiếu chuyển kho",
                    TransactionType.ExportReturn => "Phiếu hoàn trả",
                    _ => $"Phiếu {pt.TransactionType}"
                };
                var statusName = pt.ApprovalStatus == ApprovalStatus.Draft ? "Bản nháp" : "Chờ duyệt";
                ticketList.Add($"{pt.TicketCode} ({typeName} - {statusName})");
            }
            foreach (var st in pendingStocktakes)
            {
                ticketList.Add($"{st.TicketCode} (Phiếu kiểm kê - {st.Status})");
            }

            return BadRequest(
                $"Không thể đóng kho dự án '{code}' vì vẫn còn {ticketList.Count} chứng từ chưa xử lý: {string.Join(", ", ticketList)}. " +
                "Vui lòng Duyệt (nếu đã xuất/nhập thực tế) hoặc Hủy các phiếu này trước khi đóng kho.");
        }

        // Kiểm tra tồn kho dự án còn đang giữ chỗ chờ xuất hoặc chờ chuyển
        var pendingInventories = await db.ProjectInventories
            .AsNoTracking()
            .Where(pi => pi.ProjectCode == code && pi.PlannedExportQty > 0)
            .Select(pi => new { pi.MaterialCode, pi.PlannedExportQty })
            .ToListAsync(ct);

        if (pendingInventories.Count > 0)
        {
            var details = pendingInventories.Select(pi =>
                $"{pi.MaterialCode} (chờ xuất: {pi.PlannedExportQty:0.##})");
            return BadRequest(
                $"Không thể đóng kho dự án '{code}' vì vẫn còn vật tư đang ở trạng thái chờ xuất: {string.Join(", ", details)}. " +
                "Vui lòng xử lý dứt điểm các phiếu liên quan trước khi đóng kho.");
        }

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await inventory.ApplyProjectCloseTransferAsync(code, ct);
        project.Status = ProjectStatus.Closed;
        project.EndDate = VietnamClock.Today;
        project.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }
        return Ok(new { projectCode = code, status = project.Status.ToString() });
    }

    [HttpPost]
    [RequirePermission("wms.projects.create")]
    public async Task<IActionResult> Create([FromBody] CreateProjectRequest request, CancellationToken ct)
    {
        var validation = await createValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return ValidationBadRequest(validation);

        var codeExists = await db.Projects.IgnoreQueryFilters().AnyAsync(p => p.ProjectCode == request.ProjectCode, ct)
            || await db.WmsWarehouses.IgnoreQueryFilters().AnyAsync(w => w.Code == request.ProjectCode || w.Id == request.ProjectCode, ct);
        if (codeExists)
            return Conflict($"Mã dự án '{request.ProjectCode}' đã tồn tại hoặc từng được sử dụng trong hệ thống.");

        var project = new Project
        {
            ProjectCode = request.ProjectCode,
            ProjectName = request.ProjectName,
            ProjectType = request.ProjectType,
            PmId = request.PmId,
            PmName = request.PmName,
            StartDate = request.StartDate,
            EndDate = request.EndDate,
            MaterialBudget = request.MaterialBudget,
            ClientName = NormalizeOptional(request.ClientName),
            ScMembers = NormalizeOptional(request.ScMembers),
            Stage = NormalizeOptional(request.Stage),
        };
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);

        await ReplaceKeepersAsync(project.ProjectCode, request.WarehouseKeepers, ct);
        await db.SaveChangesAsync(ct);

        await EnsureProjectWarehouseAsync(project.ProjectCode, project.ProjectName, ct);

        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        var items = await MapProjectsWithStockAsync([project], ct);
        return CreatedAtAction(nameof(GetById), new { code = project.ProjectCode }, items[0]);
    }

    [HttpPut("{code}")]
    [RequirePermission("wms.projects.update")]
    public async Task<IActionResult> Update(string code, [FromBody] UpdateProjectRequest request, CancellationToken ct)
    {
        var validation = await updateValidator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return ValidationBadRequest(validation);

        var p = await db.Projects.FirstOrDefaultAsync(x => x.ProjectCode == code, ct);
        if (p is null) return NotFound();

        var newCode = string.IsNullOrWhiteSpace(request.NewProjectCode)
            ? code
            : request.NewProjectCode.Trim();

        if (!string.Equals(newCode, code, StringComparison.Ordinal))
        {
            if (newCode.Length > 50)
                return BadRequest("Mã dự án tối đa 50 ký tự.");

            var normalizedNew = newCode.ToLowerInvariant();
            var projectExists = await db.Projects.IgnoreQueryFilters()
                .AnyAsync(x => x.ProjectCode == newCode || x.ProjectCode.ToLower() == normalizedNew, ct);
            var warehouseExists = await db.WmsWarehouses.IgnoreQueryFilters()
                .AnyAsync(w => w.Id == newCode || w.Code == newCode || w.Id.ToLower() == normalizedNew || w.Code.ToLower() == normalizedNew, ct);
            if (projectExists || warehouseExists)
                return Conflict($"Mã dự án '{newCode}' đã tồn tại trong hệ thống.");

            var isInUse =
                await db.WarehouseTransactions.AnyAsync(t => t.ProjectCode == code, ct) ||
                await db.PurchasePlans.AnyAsync(x => x.ProjectCode == code, ct) ||
                await db.PurchaseOrders.AnyAsync(x => x.ProjectCode == code, ct) ||
                await db.PurchaseEstimates.AnyAsync(x => x.ProjectCode == code, ct) ||
                await db.Stocktakes.AnyAsync(x => x.WarehouseId == code, ct) ||
                await db.ProjectInventories.AnyAsync(pi =>
                    pi.ProjectCode == code &&
                    (pi.ActualImportQty != 0 || pi.ActualExportQty != 0 ||
                     pi.PlannedImportQty != 0 || pi.PlannedExportQty != 0 || pi.ReservedQty != 0), ct);

            if (isInUse)
                return Conflict("Không thể đổi mã dự án đã phát sinh giao dịch.");

            await RenameProjectAsync(p, newCode, request, ct);
            return NoContent();
        }

        p.ProjectName = request.ProjectName;
        p.PmId = request.PmId;
        p.PmName = request.PmName;
        if (request.StartDate.HasValue) p.StartDate = request.StartDate.Value;
        p.EndDate = request.EndDate;
        p.MaterialBudget = request.MaterialBudget;
        p.Status = request.Status;
        p.ClientName = NormalizeOptional(request.ClientName);
        p.ScMembers = NormalizeOptional(request.ScMembers);
        if (request.Stage != null)
        {
            p.Stage = NormalizeOptional(request.Stage);
        }
        p.UpdatedAt = DateTime.UtcNow;
        await ReplaceKeepersAsync(code, request.WarehouseKeepers, ct);

        var warehouse = await db.WmsWarehouses.FirstOrDefaultAsync(w => w.Id == code, ct);
        if (warehouse != null)
        {
            warehouse.Name = request.ProjectName;
            warehouse.UpdatedAt = DateTime.UtcNow;
        }
        else
        {
            await EnsureProjectWarehouseAsync(code, request.ProjectName, ct);
        }

        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    private async Task RenameProjectAsync(
        Project existing, string newCode, UpdateProjectRequest request, CancellationToken ct)
    {
        var oldCode = existing.ProjectCode;
        var now = DateTime.UtcNow;
        var startDate = request.StartDate ?? existing.StartDate;
        var clientName = NormalizeOptional(request.ClientName);
        var scMembers = NormalizeOptional(request.ScMembers);
        var stage = request.Stage != null ? NormalizeOptional(request.Stage) : existing.Stage;

        if (db.Database.IsRelational())
        {
            db.Entry(existing).State = EntityState.Detached;
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            await db.ProjectWarehouseKeepers
                .Where(k => k.ProjectCode == oldCode)
                .ExecuteDeleteAsync(ct);

            await db.ProjectInventories
                .Where(pi => pi.ProjectCode == oldCode)
                .ExecuteDeleteAsync(ct);

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE warehouse.projects
                SET "ProjectCode" = {newCode},
                    "ProjectName" = {request.ProjectName},
                    "PmId" = {request.PmId},
                    "PmName" = {request.PmName},
                    "StartDate" = {startDate},
                    "EndDate" = {request.EndDate},
                    "MaterialBudget" = {request.MaterialBudget},
                    "Status" = {request.Status.ToString()},
                    "ClientName" = {clientName},
                    "ScMembers" = {scMembers},
                    "Stage" = {stage},
                    "UpdatedAt" = {now}
                WHERE "ProjectCode" = {oldCode} AND "DeletedAt" IS NULL
                """, ct);

            await ReplaceKeepersAsync(newCode, request.WarehouseKeepers, ct);

            var warehouseAffected = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE warehouse.warehouses
                SET "Id" = {newCode},
                    "Code" = {newCode},
                    "Name" = {request.ProjectName},
                    "UpdatedAt" = {now}
                WHERE "Id" = {oldCode} AND "DeletedAt" IS NULL
                """, ct);

            await db.SaveChangesAsync(ct);
            if (warehouseAffected == 0)
                await EnsureProjectWarehouseAsync(newCode, request.ProjectName, ct);

            await tx.CommitAsync(ct);
            return;
        }

        // InMemory path for unit tests
        var projectType = existing.ProjectType;
        var createdAt = existing.CreatedAt;
        var clientProjectId = existing.ClientProjectId;

        var oldKeepers = await db.ProjectWarehouseKeepers
            .Where(k => k.ProjectCode == oldCode)
            .ToListAsync(ct);
        db.ProjectWarehouseKeepers.RemoveRange(oldKeepers);

        var oldZeroInv = await db.ProjectInventories
            .Where(pi => pi.ProjectCode == oldCode)
            .ToListAsync(ct);
        db.ProjectInventories.RemoveRange(oldZeroInv);

        var oldWarehouse = await db.WmsWarehouses.FirstOrDefaultAsync(w => w.Id == oldCode, ct);
        if (oldWarehouse is not null)
            db.WmsWarehouses.Remove(oldWarehouse);

        db.Projects.Remove(existing);
        await db.SaveChangesAsync(ct);

        db.Projects.Add(new Project
        {
            ProjectCode = newCode,
            ProjectName = request.ProjectName,
            ProjectType = projectType,
            PmId = request.PmId,
            PmName = request.PmName,
            StartDate = startDate,
            EndDate = request.EndDate,
            MaterialBudget = request.MaterialBudget,
            Status = request.Status,
            ClientProjectId = clientProjectId,
            ClientName = clientName,
            ScMembers = scMembers,
            Stage = stage,
            CreatedAt = createdAt,
            UpdatedAt = now,
        });

        await ReplaceKeepersAsync(newCode, request.WarehouseKeepers, ct);
        await EnsureProjectWarehouseAsync(newCode, request.ProjectName, ct);
        await db.SaveChangesAsync(ct);
    }

    [HttpPatch("{code}/warehouse-config")]
    [RequirePermission("wms.warehouse_projects.update")]
    public async Task<ActionResult<ProjectDto>> UpdateWarehouseConfig(
        string code,
        [FromBody] UpdateProjectWarehouseConfigRequest request,
        CancellationToken ct = default)
    {
        if (request.MaterialBudget.HasValue && !CanViewPrices())
        {
            return Forbid();
        }

        var project = await db.Projects.FirstOrDefaultAsync(p => p.ProjectCode == code, ct);
        if (project is null) return NotFound();

        var errors = new Dictionary<string, string[]>();

        if (request.MaterialBudget.HasValue)
        {
            var budget = request.MaterialBudget.Value;
            if (budget <= 0)
            {
                errors["materialBudget"] = ["Vui lòng nhập ngân sách vật tư"];
            }
            else if (budget > WmsValueLimits.MaxMaterialBudget)
            {
                errors["materialBudget"] = ["Ngân sách vật tư vượt quá giới hạn cho phép (tối đa 9.999.999.999.999.999 đ)."];
            }
        }

        IReadOnlyList<ProjectWarehouseKeeperDto>? normalizedKeepers = null;
        if (request.WarehouseKeepers is not null)
        {
            normalizedKeepers = NormalizeKeepers(request.WarehouseKeepers);
            if (normalizedKeepers.Count == 0)
            {
                errors["warehouseKeepers"] = ["Chọn ít nhất 1 thủ kho phụ trách"];
            }
        }

        if (errors.Count > 0)
        {
            return BadRequest(new { errors });
        }

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        if (request.MaterialBudget.HasValue)
        {
            project.MaterialBudget = request.MaterialBudget.Value;
        }

        project.UpdatedAt = DateTime.UtcNow;

        if (normalizedKeepers is not null)
        {
            await ReplaceKeepersAsync(project.ProjectCode, normalizedKeepers, ct);
        }

        await EnsureProjectWarehouseAsync(project.ProjectCode, project.ProjectName, ct);
        await db.SaveChangesAsync(ct);

        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        var items = await MapProjectsWithStockAsync([project], ct);
        return Ok(items[0]);
    }

    [HttpPatch("{code}/stage")]
    [HttpPut("{code}/stage")]
    [RequirePermission("wms.projects.update")]
    public async Task<IActionResult> UpdateStage(string code, [FromBody] UpdateProjectStageRequest request, CancellationToken ct)
    {
        var project = await db.Projects.FirstOrDefaultAsync(p => p.ProjectCode == code, ct);
        if (project is null) return NotFound();
        project.Stage = NormalizeOptional(request.Stage);
        project.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Ok(new { success = true, stage = project.Stage });
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("wms.projects.update")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var projects = await db.Projects
            .IgnoreQueryFilters()
            .Where(p => p.DeletedAt == null
                        && p.ProjectCode != "KhoTong"
                        && p.ProjectType != ProjectType.GeneralWarehouse)
            .ToListAsync(ct);

        if (projects.Count == 0)
            return Ok(new AdminClearResultDto(0, 0, 0, "Danh sách dự án hiện tại đang trống."));

        var warehouses = await db.WmsWarehouses
            .IgnoreQueryFilters()
            .Where(w => w.Id != "KhoTong" && w.Code != "KhoTong")
            .ToListAsync(ct);

        var usedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var txRows = await db.WarehouseTransactions
            .IgnoreQueryFilters()
            .Select(t => new { t.ProjectCode, t.BeneficiaryProjectCode, t.WarehouseId, t.FromWarehouseId, t.ToWarehouseId })
            .ToListAsync(ct);
        foreach (var t in txRows)
        {
            if (!string.IsNullOrWhiteSpace(t.ProjectCode)) usedCodes.Add(t.ProjectCode);
            if (!string.IsNullOrWhiteSpace(t.BeneficiaryProjectCode)) usedCodes.Add(t.BeneficiaryProjectCode);
            if (!string.IsNullOrWhiteSpace(t.WarehouseId)) usedCodes.Add(t.WarehouseId);
            if (!string.IsNullOrWhiteSpace(t.FromWarehouseId)) usedCodes.Add(t.FromWarehouseId);
            if (!string.IsNullOrWhiteSpace(t.ToWarehouseId)) usedCodes.Add(t.ToWarehouseId);
        }

        usedCodes.UnionWith(await db.PurchasePlans.IgnoreQueryFilters().Where(x => x.ProjectCode != null).Select(x => x.ProjectCode!).Distinct().ToListAsync(ct));
        usedCodes.UnionWith(await db.PurchaseOrders.IgnoreQueryFilters().Where(x => x.ProjectCode != null).Select(x => x.ProjectCode!).Distinct().ToListAsync(ct));
        usedCodes.UnionWith(await db.PurchaseEstimates.IgnoreQueryFilters().Where(x => x.ProjectCode != null).Select(x => x.ProjectCode!).Distinct().ToListAsync(ct));
        usedCodes.UnionWith(await db.PurchaseContracts.IgnoreQueryFilters().Where(x => x.ProjectCode != null).Select(x => x.ProjectCode!).Distinct().ToListAsync(ct));
        usedCodes.UnionWith(await db.PurchaseDefects.IgnoreQueryFilters().Where(x => x.ProjectCode != null).Select(x => x.ProjectCode!).Distinct().ToListAsync(ct));

        var loanRows = await db.ProjectMaterialLoans
            .IgnoreQueryFilters()
            .Select(l => new { l.BorrowingProjectCode, l.LendingProjectCode })
            .ToListAsync(ct);
        foreach (var l in loanRows)
        {
            if (!string.IsNullOrWhiteSpace(l.BorrowingProjectCode)) usedCodes.Add(l.BorrowingProjectCode);
            if (!string.IsNullOrWhiteSpace(l.LendingProjectCode)) usedCodes.Add(l.LendingProjectCode);
        }

        usedCodes.UnionWith(await db.Stocktakes.IgnoreQueryFilters().Where(s => s.WarehouseId != null).Select(s => s.WarehouseId).Distinct().ToListAsync(ct));
        usedCodes.UnionWith(await db.ProjectInventories
            .Where(pi => (pi.ActualImportQty - pi.ActualExportQty) != 0
                         || pi.ActualImportQty != 0
                         || pi.ActualExportQty != 0
                         || pi.PlannedImportQty != 0
                         || pi.PlannedExportQty != 0
                         || pi.ReservedQty != 0)
            .Select(pi => pi.ProjectCode)
            .Distinct()
            .ToListAsync(ct));
        usedCodes.UnionWith(await db.WarehouseInventories
            .Where(wi => wi.Qty != 0)
            .Select(wi => wi.WarehouseId)
            .Distinct()
            .ToListAsync(ct));

        var unusedProjects = new List<Project>();
        var keptCount = 0;

        foreach (var p in projects)
        {
            var matchingWhIds = warehouses
                .Where(w => string.Equals(w.Id, p.ProjectCode, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(w.Code, p.ProjectCode, StringComparison.OrdinalIgnoreCase))
                .Select(w => w.Id)
                .ToList();

            var isInUse = usedCodes.Contains(p.ProjectCode)
                          || matchingWhIds.Any(id => usedCodes.Contains(id));

            if (isInUse)
                keptCount++;
            else
                unusedProjects.Add(p);
        }

        if (unusedProjects.Count > 0)
        {
            var unusedCodes = unusedProjects.Select(p => p.ProjectCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unusedWhIds = warehouses
                .Where(w => unusedCodes.Contains(w.Id) || unusedCodes.Contains(w.Code))
                .Select(w => w.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var keepers = await db.ProjectWarehouseKeepers.Where(k => unusedCodes.Contains(k.ProjectCode)).ToListAsync(ct);
            if (keepers.Count > 0) db.ProjectWarehouseKeepers.RemoveRange(keepers);

            var tasks = await db.ProjectConstructionTasks.IgnoreQueryFilters().Where(t => unusedCodes.Contains(t.ProjectCode)).ToListAsync(ct);
            if (tasks.Count > 0) db.ProjectConstructionTasks.RemoveRange(tasks);

            var bottlenecks = await db.ProjectBottlenecks.IgnoreQueryFilters().Where(b => unusedCodes.Contains(b.ProjectCode)).ToListAsync(ct);
            if (bottlenecks.Count > 0) db.ProjectBottlenecks.RemoveRange(bottlenecks);

            var docs = await db.ProjectDocuments.IgnoreQueryFilters().Where(d => unusedCodes.Contains(d.ProjectCode)).ToListAsync(ct);
            if (docs.Count > 0) db.ProjectDocuments.RemoveRange(docs);

            var reqs = await db.ProjectRequests.IgnoreQueryFilters().Where(r => unusedCodes.Contains(r.ProjectCode)).ToListAsync(ct);
            if (reqs.Count > 0) db.ProjectRequests.RemoveRange(reqs);

            var meetings = await db.ProjectMeetings.IgnoreQueryFilters().Where(m => unusedCodes.Contains(m.ProjectCode)).ToListAsync(ct);
            if (meetings.Count > 0)
            {
                var meetingIds = meetings.Select(m => m.Id).ToList();
                var actions = await db.ProjectMeetingActions.Where(a => meetingIds.Contains(a.MeetingId)).ToListAsync(ct);
                if (actions.Count > 0) db.ProjectMeetingActions.RemoveRange(actions);
                db.ProjectMeetings.RemoveRange(meetings);
            }

            var snapshots = await db.ProjectGanttSnapshots.Where(s => unusedCodes.Contains(s.ProjectCode)).ToListAsync(ct);
            if (snapshots.Count > 0)
            {
                var snapIds = snapshots.Select(s => s.Id).ToList();
                var snapItems = await db.ProjectGanttSnapshotItems.Where(i => snapIds.Contains(i.SnapshotId)).ToListAsync(ct);
                if (snapItems.Count > 0) db.ProjectGanttSnapshotItems.RemoveRange(snapItems);
                db.ProjectGanttSnapshots.RemoveRange(snapshots);
            }

            var boms = await db.ProjectBoms.Where(b => unusedCodes.Contains(b.ProjectCode)).ToListAsync(ct);
            if (boms.Count > 0) db.ProjectBoms.RemoveRange(boms);

            var projInvs = await db.ProjectInventories.Where(pi => unusedCodes.Contains(pi.ProjectCode)).ToListAsync(ct);
            if (projInvs.Count > 0) db.ProjectInventories.RemoveRange(projInvs);

            if (unusedWhIds.Count > 0)
            {
                var whInvs = await db.WarehouseInventories.Where(wi => unusedWhIds.Contains(wi.WarehouseId)).ToListAsync(ct);
                if (whInvs.Count > 0) db.WarehouseInventories.RemoveRange(whInvs);

                var whToDelete = warehouses.Where(w => unusedWhIds.Contains(w.Id)).ToList();
                if (whToDelete.Count > 0) db.WmsWarehouses.RemoveRange(whToDelete);
            }

            db.Projects.RemoveRange(unusedProjects);
            await db.SaveChangesAsync(ct);
        }

        if (tx is not null)
            await tx.CommitAsync(ct);

        var hardDeletedCount = unusedProjects.Count;
        var totalProcessed = hardDeletedCount + keptCount;
        var message = $"Đã dọn sạch {hardDeletedCount} dự án chưa phát sinh giao dịch (giữ lại {keptCount} dự án đã có dữ liệu liên kết).";
        return Ok(new AdminClearResultDto(totalProcessed, hardDeletedCount, keptCount, message));
    }

    [HttpDelete("{code}")]
    [Authorize(Roles = RolePermissionTemplates.AdminRole)]
    public async Task<IActionResult> Delete(string code, CancellationToken ct)
    {
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var project = await db.Projects.FirstOrDefaultAsync(p => p.ProjectCode == code, ct);
        if (project is null) return NotFound();

        // 1. Kiểm tra mặt hàng: không cho phép xóa nếu có bất kỳ tồn kho thực tế, dự kiến, hoặc giữ chỗ nào
        var hasStock = await db.ProjectInventories.AnyAsync(pi =>
            pi.ProjectCode == code && (
                (pi.ActualImportQty - pi.ActualExportQty) != 0
                || pi.PlannedImportQty != 0
                || pi.PlannedExportQty != 0
                || pi.ReservedQty != 0), ct);

        if (hasStock)
        {
            return BadRequest("Không thể xóa kho dự án đang có mặt hàng hoặc tồn kho vật tư.");
        }

        // 2. Kiểm tra chứng từ phát sinh (Nhập / Xuất / Chuyển kho)
        var hasTransactions = await db.WarehouseTransactions.AnyAsync(t =>
            t.ProjectCode == code || t.FromWarehouseId == code || t.ToWarehouseId == code, ct);

        if (hasTransactions)
        {
            return BadRequest("Không thể xóa kho dự án đã phát sinh chứng từ nhập/xuất/chuyển kho.");
        }

        // 3. Kiểm tra phiếu mượn vật tư
        var hasLoans = await db.ProjectMaterialLoans.AnyAsync(l =>
            l.BorrowingProjectCode == code || l.LendingProjectCode == code, ct);

        if (hasLoans)
        {
            return BadRequest("Không thể xóa kho dự án đang có phiếu mượn/cho mượn vật tư.");
        }

        // 4. Kiểm tra kế hoạch mua hàng (KHMH / MHPS)
        var hasPurchasePlans = await db.PurchasePlans.AnyAsync(pp => pp.ProjectCode == code, ct);
        if (hasPurchasePlans)
        {
            return BadRequest("Không thể xóa dự án/kho dự án đã phát sinh kế hoạch mua hàng (KHMH/MHPS).");
        }

        // 5. Kiểm tra đơn đặt hàng (PO)
        var hasPurchaseOrders = await db.PurchaseOrders.AnyAsync(po => po.ProjectCode == code, ct);
        if (hasPurchaseOrders)
        {
            return BadRequest("Không thể xóa dự án/kho dự án đã phát sinh đơn đặt hàng (PO).");
        }

        // 6. Kiểm tra dự toán mua sắm
        var hasPurchaseEstimates = await db.PurchaseEstimates.AnyAsync(pe => pe.ProjectCode == code, ct);
        if (hasPurchaseEstimates)
        {
            return BadRequest("Không thể xóa dự án đã phát sinh dự toán mua sắm.");
        }

        // 7. Kiểm tra hợp đồng mua hàng
        var hasPurchaseContracts = await db.PurchaseContracts.AnyAsync(pc => pc.ProjectCode == code, ct);
        if (hasPurchaseContracts)
        {
            return BadRequest("Không thể xóa dự án đã phát sinh hợp đồng mua hàng.");
        }

        // 8. Kiểm tra phiếu hàng lỗi/bảo hành
        var hasPurchaseDefects = await db.PurchaseDefects.AnyAsync(pd => pd.ProjectCode == code, ct);
        if (hasPurchaseDefects)
        {
            return BadRequest("Không thể xóa dự án đã phát sinh phiếu hàng lỗi/bảo hành.");
        }

        // 9. Kiểm tra phiếu kiểm kê kho
        var warehouse = await db.WmsWarehouses.FirstOrDefaultAsync(w => w.Id == code || w.Code == code, ct);
        var warehouseId = warehouse?.Id;
        var hasStocktakes = await db.Stocktakes.AnyAsync(
            s => s.WarehouseId == code || (warehouseId != null && s.WarehouseId == warehouseId), ct);
        if (hasStocktakes)
        {
            return BadRequest("Không thể xóa dự án/kho dự án đã phát sinh phiếu kiểm kê kho.");
        }

        // Kiểm tra kho dự án tương ứng (nếu có và chưa phát sinh tồn kho/giao dịch)
        if (warehouse != null)
        {
            var hasWarehouseStock = await db.WarehouseInventories.AnyAsync(wi => wi.WarehouseId == warehouse.Id && wi.Qty != 0, ct);
            if (hasWarehouseStock)
            {
                return BadRequest("Không thể xóa dự án vì kho vật tư liên kết vẫn còn tồn kho.");
            }

            var hasWarehouseTx = await db.WarehouseTransactions.AnyAsync(t => t.WarehouseId == warehouse.Id || t.FromWarehouseId == warehouse.Id || t.ToWarehouseId == warehouse.Id, ct);
            if (hasWarehouseTx)
            {
                return BadRequest("Không thể xóa dự án vì kho vật tư liên kết đã phát sinh chứng từ nhập/xuất/chuyển kho.");
            }

            warehouse.DeletedAt = DateTime.UtcNow;
            warehouse.UpdatedAt = DateTime.UtcNow;
        }

        // Thực hiện xóa mềm dự án (chỉ sau khi mọi kiểm tra đều pass)
        project.DeletedAt = DateTime.UtcNow;

        // Xóa sạch các dòng tồn kho rỗng của dự án (nếu có)
        var inventories = await db.ProjectInventories
            .Where(pi => pi.ProjectCode == code)
            .ToListAsync(ct);
        if (inventories.Count > 0)
        {
            db.ProjectInventories.RemoveRange(inventories);
        }

        // Dọn dẹp phân công thủ kho
        var keepers = await db.ProjectWarehouseKeepers
            .Where(k => k.ProjectCode == code)
            .ToListAsync(ct);
        if (keepers.Count > 0)
        {
            db.ProjectWarehouseKeepers.RemoveRange(keepers);
        }

        // Xóa mềm các công việc thi công đính kèm (nếu có)
        var tasks = await db.ProjectConstructionTasks
            .Where(t => t.ProjectCode == code)
            .ToListAsync(ct);
        foreach (var task in tasks)
        {
            task.DeletedAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }
        return NoContent();
    }

    private async Task<List<ProjectDto>> MapProjectsWithStockAsync(
        List<Project> projects, CancellationToken ct)
    {
        if (projects.Count == 0) return [];

        var codes = projects.Select(p => p.ProjectCode).ToList();
        var stockRows = await db.ProjectInventories
            .Where(pi => codes.Contains(pi.ProjectCode))
            .GroupBy(pi => pi.ProjectCode)
            .Select(g => new
            {
                ProjectCode = g.Key,
                StockActualQty = g.Sum(pi => pi.ActualImportQty - pi.ActualExportQty),
                StockPlannedQty = g.Sum(pi =>
                    (pi.ActualImportQty - pi.ActualExportQty) + pi.PlannedImportQty),
                StockReservedQty = g.Sum(pi => pi.ReservedQty),
                StockMaterialCount = g.Count(pi =>
                    pi.ActualImportQty - pi.ActualExportQty != 0
                    || pi.PlannedImportQty != 0
                    || pi.PlannedExportQty != 0
                    || pi.ReservedQty != 0),
            })
            .ToListAsync(ct);

        var stockByCode = stockRows.ToDictionary(x => x.ProjectCode);
        var approvedByCode = await projectBudget.GetApprovedImportValuesAsync(codes, ct);

        var keepers = await db.ProjectWarehouseKeepers.AsNoTracking()
            .Where(k => codes.Contains(k.ProjectCode))
            .OrderBy(k => k.DisplayName)
            .ToListAsync(ct);
        var keepersByCode = keepers
            .GroupBy(k => k.ProjectCode)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ProjectWarehouseKeeperDto>)g
                    .Select(k => new ProjectWarehouseKeeperDto(k.UserId, k.DisplayName))
                    .ToList());

        return projects.Select(p =>
        {
            stockByCode.TryGetValue(p.ProjectCode, out var stock);
            approvedByCode.TryGetValue(p.ProjectCode, out var approvedImportValue);
            keepersByCode.TryGetValue(p.ProjectCode, out var projectKeepers);
            var remaining = p.MaterialBudget - approvedImportValue;
            return new ProjectDto(
                p.ProjectCode, p.ProjectName, p.ProjectType.ToString(),
                p.PmId, p.PmName, p.StartDate, p.EndDate, p.MaterialBudget, p.Status.ToString(),
                p.ClientName, p.ScMembers,
                stock?.StockActualQty ?? 0,
                stock?.StockPlannedQty ?? 0,
                stock?.StockReservedQty ?? 0,
                stock?.StockMaterialCount ?? 0,
                approvedImportValue,
                remaining,
                projectKeepers ?? [],
                p.Stage);
        }).ToList();
    }

    private async Task<(Dictionary<string, decimal> FromPo, Dictionary<string, decimal> FromGeneral)>
        SumIssuedToSiteByMaterialAsync(string projectCode, CancellationToken ct)
    {
        var fromPo = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var fromGeneral = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var imports = await db.WarehouseTransactions
            .AsNoTracking()
            .Include(t => t.Items)
            .Where(t =>
                t.TransactionType == TransactionType.Import
                && t.IsDirectProcurement
                && t.ApprovalStatus == ApprovalStatus.Approved
                && t.BeneficiaryProjectCode == projectCode)
            .ToListAsync(ct);

        foreach (var import in imports)
        {
            var map = PurchaseOrderReceiptService.IsIssueFromGeneralWarehouse(import)
                ? fromGeneral
                : fromPo;
            foreach (var item in import.Items)
            {
                if (string.IsNullOrWhiteSpace(item.MaterialCode) || item.Quantity <= 0)
                    continue;
                map[item.MaterialCode] = map.GetValueOrDefault(item.MaterialCode) + item.Quantity;
            }
        }

        return (fromPo, fromGeneral);
    }

    private async Task<(
        Dictionary<string, decimal> EstimatedByMaterial,
        Dictionary<string, decimal> PlannedByMaterial,
        Dictionary<string, (string Name, string Unit)> MaterialFallbacks)>
        LoadProjectEstimateAndPlanQuantitiesAsync(string projectCode, CancellationToken ct)
    {
        var estimatedByMaterial = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var plannedByMaterial = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        var materialFallbacks = new Dictionary<string, (string Name, string Unit)>(StringComparer.OrdinalIgnoreCase);

        var estimateRows = await (
            from e in db.PurchaseEstimates.AsNoTracking()
            join v in db.PurchaseEstimateVersions.AsNoTracking()
                on e.Id equals v.EstimateId
            join l in db.PurchaseEstimateLines.AsNoTracking()
                on v.Id equals l.VersionId
            where e.ProjectCode == projectCode
                  && e.Status == PurchaseEstimateStatuses.Approved
                  && v.VersionNumber == e.CurrentVersion
                  && l.NewQty > 0
                  && l.MaterialCode != null
                  && l.MaterialCode != ""
            select new
            {
                l.MaterialCode,
                l.MaterialName,
                l.Unit,
                l.NewQty,
            }).ToListAsync(ct);

        foreach (var row in estimateRows)
        {
            var materialCode = row.MaterialCode?.Trim();
            if (string.IsNullOrWhiteSpace(materialCode))
                continue;

            estimatedByMaterial[materialCode] = estimatedByMaterial.GetValueOrDefault(materialCode) + row.NewQty;
            MergeMaterialFallback(materialFallbacks, materialCode, row.MaterialName, row.Unit);
        }

        var planRows = await (
            from p in db.PurchasePlans.AsNoTracking()
            join l in db.PurchasePlanLines.AsNoTracking()
                on p.Code equals l.PlanCode
            where p.ProjectCode == projectCode
                  && p.IsLatestRevision
                  && p.TargetScope != PurchaseTargetScopes.Factory
                  && (p.Status == PurchasePlanStatuses.Approved
                      || p.Status == PurchasePlanStatuses.ActiveLegacy
                      || p.Status == PurchasePlanStatuses.Closed)
                  && l.Quantity > 0
                  && l.MaterialCode != null
                  && l.MaterialCode != ""
                  && (l.LineType == null || l.LineType == "" || l.LineType == PurchasePlanLineTypes.Material)
            select new
            {
                l.MaterialCode,
                l.ProductName,
                l.Unit,
                l.Quantity,
            }).ToListAsync(ct);

        foreach (var row in planRows)
        {
            var materialCode = row.MaterialCode?.Trim();
            if (string.IsNullOrWhiteSpace(materialCode))
                continue;

            plannedByMaterial[materialCode] = plannedByMaterial.GetValueOrDefault(materialCode) + row.Quantity;
            MergeMaterialFallback(materialFallbacks, materialCode, row.ProductName, row.Unit);
        }

        return (estimatedByMaterial, plannedByMaterial, materialFallbacks);
    }

    private static void MergeMaterialFallback(
        Dictionary<string, (string Name, string Unit)> fallbacks,
        string materialCode,
        string? name,
        string? unit)
    {
        var cleanName = string.IsNullOrWhiteSpace(name) ? string.Empty : name.Trim();
        var cleanUnit = string.IsNullOrWhiteSpace(unit) ? string.Empty : unit.Trim();
        if (cleanName.Length == 0 && cleanUnit.Length == 0)
            return;

        if (!fallbacks.TryGetValue(materialCode, out var existing))
        {
            fallbacks[materialCode] = (cleanName, cleanUnit);
            return;
        }

        var mergedName = existing.Name.Length > 0 ? existing.Name : cleanName;
        var mergedUnit = existing.Unit.Length > 0 ? existing.Unit : cleanUnit;
        fallbacks[materialCode] = (mergedName, mergedUnit);
    }

    private bool CanViewPrices() =>
        User is not null
            ? PriceVisibility.CanViewPrices(User)
            : currentUser is not null && PriceVisibility.CanViewPrices(currentUser);

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static ProjectLedgerEntryDto MapLedgerEntry(WarehouseTransaction t)
    {
        var itemQty = t.Items.Sum(i => i.Quantity);
        decimal? totalValue = t.TransactionType == TransactionType.Import
            && !PurchaseOrderReceiptService.IsIssueFromGeneralWarehouse(t)
            ? t.Items.Sum(i => WmsMapper.ComputeTransactionLineAmount(i.Quantity, i.UnitPrice, i.KgPerUnit))
            : null;

        return new ProjectLedgerEntryDto(
            t.Id.ToString(),
            t.TransactionType switch
            {
                TransactionType.Import => "import",
                TransactionType.Export => "export",
                TransactionType.Transfer => "transfer",
                _ => "other"
            },
            t.TicketCode,
            WmsMapper.FormatDate(t.CreatedAt),
            WmsMapper.ToClientApprovalStatus(t.ApprovalStatus),
            itemQty,
            totalValue);
    }

    private static BadRequestObjectResult ValidationBadRequest(FluentValidation.Results.ValidationResult validation)
    {
        var errors = validation.Errors
            .GroupBy(e => JsonNamingPolicy.CamelCase.ConvertName(e.PropertyName))
            .ToDictionary(
                g => g.Key,
                g => g.Select(e => e.ErrorMessage).ToArray());

        return new BadRequestObjectResult(new { errors });
    }
}
