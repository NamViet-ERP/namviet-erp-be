using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Purchasing;

[ApiController]
[Route("api/purchasing/plans")]
[Authorize]
public class PurchasePlansController(
    IPurchasePlanService plans,
    IPurchasePlanImportService importService,
    ISupplierMaterialRiskService supplierMaterialRisks,
    WarehouseDbContext db,
    ICurrentUser? currentUser = null) : ControllerBase
{
    [HttpGet]
    [RequireAnyPermission("purchasing.plans.view", "purchasing.factory.view")]
    public async Task<ActionResult<PurchasePlanPagedResponse>> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? code = null,
        [FromQuery] string? projectCode = null,
        [FromQuery] string? status = null,
        [FromQuery] string? search = null,
        [FromQuery] DateOnly? dateFrom = null,
        [FromQuery] DateOnly? dateTo = null,
        [FromQuery] string? kind = null,
        [FromQuery] bool orderableOnly = false,
        [FromQuery] bool groupByRoot = false,
        [FromQuery] string? targetScope = null,
        CancellationToken ct = default) =>
        Ok(await plans.ListAsync(
            page, pageSize, code, projectCode, status, search, dateFrom, dateTo, kind, orderableOnly, groupByRoot, targetScope, ct));

    [HttpGet("variance")]
    [RequireAnyPermission("purchasing.plans.view", "purchasing.factory.view")]
    public async Task<ActionResult<IReadOnlyList<PurchasePlanVarianceDto>>> GetVariance(
        [FromQuery] string? planCode = null,
        [FromQuery] string? projectCode = null,
        CancellationToken ct = default) =>
        Ok(await plans.GetVarianceAsync(planCode, projectCode, ct));

    /// <summary>
    /// Cảnh báo mềm KHMH: NCC + vật tư có ≥5 HL/3 tháng hoặc ≥2 phiếu BH.
    /// Không chặn lưu/duyệt.
    /// </summary>
    [HttpPost("supplier-material-risks")]
    [RequireAnyPermission("purchasing.plans.view", "purchasing.factory.view")]
    public async Task<ActionResult<IReadOnlyList<SupplierMaterialRiskDto>>> LookupSupplierMaterialRisks(
        [FromBody] SupplierMaterialRiskLookupRequest request,
        CancellationToken ct = default) =>
        Ok(await supplierMaterialRisks.LookupAsync(request, ct));

    [HttpGet("{code}")]
    [RequireAnyPermission("purchasing.plans.view", "purchasing.factory.view")]
    public async Task<ActionResult<PurchasePlanDetailDto>> GetByCode(string code, CancellationToken ct)
    {
        var item = await plans.GetByCodeAsync(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost]
    [RequireAnyPermission("purchasing.plans.create", "purchasing.factory.create")]
    public async Task<ActionResult<PurchasePlanDetailDto>> Create(
        [FromBody] CreatePurchasePlanRequest request, CancellationToken ct)
    {
        var created = await plans.CreateAsync(request, ct);
        return CreatedAtAction(nameof(GetByCode), new { code = created.Code }, created);
    }

    [HttpPut("{code}")]
    [RequireAnyPermission("purchasing.plans.update", "purchasing.factory.update")]
    public async Task<ActionResult<PurchasePlanDetailDto>> Update(
        string code, [FromBody] UpdatePurchasePlanRequest request, CancellationToken ct)
    {
        var updated = await plans.UpdateAsync(code, request, ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpDelete("clear-all")]
    [AdminMaintenanceClearGate]
    [RequirePermission("purchasing.plans.update")]
    public async Task<ActionResult<AdminClearResultDto>> ClearAll(CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

        var allPlans = await db.PurchasePlans
            .IgnoreQueryFilters()
            .Where(p => p.DeletedAt == null)
            .ToListAsync(ct);

        if (allPlans.Count == 0)
            return Ok(new AdminClearResultDto(0, 0, 0, "Danh sách kế hoạch mua hàng hiện tại đang trống."));

        var poLinkedPlanCodes = (await db.PurchaseOrders
            .IgnoreQueryFilters()
            .Where(po => po.PlanCode != null)
            .Select(po => po.PlanCode!)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var txLinkedPlanCodes = (await db.WarehouseTransactions
            .Where(t => t.PurchasePlanCode != null)
            .Select(t => t.PurchasePlanCode!)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var lineUsedPlanCodes = (await db.PurchasePlanLines
            .Where(l => l.OrderedQty > 0 || l.ReceivedQty > 0 || l.DefectQty > 0 || l.FactoryIssuedQty > 0 || l.GeneralIssuedQty > 0)
            .Select(l => l.PlanCode)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var childSupersedingParentCodes = allPlans
            .Where(p => !string.IsNullOrWhiteSpace(p.SupersedesPlanCode))
            .Select(p => p.SupersedesPlanCode!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var childRemakeParentCodes = allPlans
            .Where(p => !string.IsNullOrWhiteSpace(p.RemadeFromCode))
            .Select(p => p.RemadeFromCode!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var deletable = new List<PurchasePlan>();
        var skippedCount = 0;

        foreach (var plan in allPlans)
        {
            var isDeletableStatus = string.Equals(plan.Status, PurchasePlanStatuses.Draft, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(plan.Status, PurchasePlanStatuses.Rejected, StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(plan.Status, "cancelled", StringComparison.OrdinalIgnoreCase);

            var isUsedOrReferenced = poLinkedPlanCodes.Contains(plan.Code)
                || txLinkedPlanCodes.Contains(plan.Code)
                || lineUsedPlanCodes.Contains(plan.Code)
                || !string.IsNullOrWhiteSpace(plan.SupersededByPlanCode)
                || !string.IsNullOrWhiteSpace(plan.RemadeToCode)
                || childSupersedingParentCodes.Contains(plan.Code)
                || childRemakeParentCodes.Contains(plan.Code);

            if (isDeletableStatus && !isUsedOrReferenced)
                deletable.Add(plan);
            else
                skippedCount++;
        }

        if (deletable.Count > 0)
        {
            var deletableCodes = deletable.Select(p => p.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var now = DateTime.UtcNow;

            var linkedEstimates = await db.PurchaseEstimates
                .Where(e => e.ConvertedPlanCode != null && deletableCodes.Contains(e.ConvertedPlanCode))
                .ToListAsync(ct);
            foreach (var estimate in linkedEstimates)
            {
                estimate.ConvertedPlanCode = null;
                estimate.UpdatedAt = now;
            }

            foreach (var surviving in allPlans.Where(p => !deletableCodes.Contains(p.Code)))
            {
                if (!string.IsNullOrWhiteSpace(surviving.RemadeToCode)
                    && deletableCodes.Contains(surviving.RemadeToCode))
                {
                    surviving.RemadeToCode = null;
                    surviving.UpdatedAt = now;
                }
            }

            var lines = await db.PurchasePlanLines
                .Where(l => deletableCodes.Contains(l.PlanCode))
                .ToListAsync(ct);
            if (lines.Count > 0)
            {
                var lineIds = lines.Select(l => l.Id).ToHashSet();
                var quotes = await db.PurchasePlanLineQuotes
                    .Where(q => lineIds.Contains(q.PlanLineId))
                    .ToListAsync(ct);
                if (quotes.Count > 0)
                    db.PurchasePlanLineQuotes.RemoveRange(quotes);

                db.PurchasePlanLines.RemoveRange(lines);
            }

            db.PurchasePlans.RemoveRange(deletable);
            await db.SaveChangesAsync(ct);
        }

        if (tx is not null)
            await tx.CommitAsync(ct);

        var hardDeleted = deletable.Count;
        var total = hardDeleted + skippedCount;
        return Ok(new AdminClearResultDto(total, hardDeleted, skippedCount,
            $"Đã xóa {hardDeleted} kế hoạch mua hàng nháp/từ chối (giữ lại {skippedCount} kế hoạch đã duyệt/chờ duyệt/đã tạo PO)."));
    }

    [HttpDelete("{code}")]
    [RequireAnyPermission("purchasing.plans.update", "purchasing.factory.update")]
    public async Task<IActionResult> Delete(string code, CancellationToken ct)
    {
        var deleted = await plans.DeleteAsync(code, ct);
        return deleted ? NoContent() : NotFound();
    }

    [HttpPost("{code}/submit")]
    [RequireAnyPermission("purchasing.plans.submit", "purchasing.factory.update")]
    public async Task<ActionResult<PurchasePlanDetailDto>> Submit(string code, CancellationToken ct)
    {
        var item = await plans.SubmitAsync(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/approve-l1")]
    [RequirePermission("purchasing.plans.approve_l1")]
    public async Task<ActionResult<PurchasePlanDetailDto>> ApproveL1(string code, CancellationToken ct)
    {
        var item = await plans.ApproveL1Async(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/approve-l2")]
    [RequirePermission("purchasing.plans.approve_l2")]
    public async Task<ActionResult<PurchasePlanDetailDto>> ApproveL2(string code, CancellationToken ct)
    {
        var item = await plans.ApproveL2Async(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/unapprove")]
    [RequireAnyPermission("purchasing.plans.update", "purchasing.factory.update")]
    public async Task<ActionResult<PurchasePlanDetailDto>> Unapprove(string code, CancellationToken ct)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();
        var item = await plans.UnapproveAsync(code, ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/reject")]
    [RequirePermission("purchasing.plans.reject")]
    public async Task<ActionResult<PurchasePlanDetailDto>> Reject(
        string code, [FromBody] RejectPurchasePlanRequest? request, CancellationToken ct)
    {
        var item = await plans.RejectAsync(code, request ?? new RejectPurchasePlanRequest(null), ct);
        return item is null ? NotFound() : Ok(item);
    }

    [HttpPost("{code}/remake")]
    [RequirePermission("purchasing.plans.remake")]
    public async Task<ActionResult<PurchasePlanDetailDto>> Remake(string code, CancellationToken ct)
    {
        var created = await plans.RemakeAsync(code, ct);
        return CreatedAtAction(nameof(GetByCode), new { code = created.Code }, created);
    }

    [HttpPost("{code}/revise")]
    [RequireAnyPermission("purchasing.plans.update", "purchasing.factory.update")]
    public async Task<ActionResult<PurchasePlanDetailDto>> Revise(string code, CancellationToken ct)
    {
        var created = await plans.ReviseAsync(code, ct);
        return CreatedAtAction(nameof(GetByCode), new { code = created.Code }, created);
    }

    [HttpGet("{code}/revisions")]
    [RequireAnyPermission("purchasing.plans.view", "purchasing.factory.view")]
    public async Task<ActionResult<IReadOnlyList<PurchasePlanRevisionDto>>> ListRevisions(
        string code, CancellationToken ct)
    {
        var items = await plans.ListRevisionsAsync(code, ct);
        return items is null ? NotFound() : Ok(items);
    }

    [HttpPost("{code}/revisions")]
    [RequireAnyPermission("purchasing.plans.update", "purchasing.factory.update")]
    public async Task<ActionResult<PurchasePlanRevisionDto>> CreateRevision(
        string code, [FromBody] CreatePurchasePlanRevisionRequest? request, CancellationToken ct)
    {
        var dto = await plans.CreateRevisionAsync(code, request, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPut("{code}/revisions/{revisionId:int}")]
    [RequireAnyPermission("purchasing.plans.update", "purchasing.factory.update")]
    public async Task<ActionResult<PurchasePlanRevisionDto>> UpdateRevision(
        string code, int revisionId, [FromBody] UpdatePurchasePlanRevisionRequest request, CancellationToken ct)
    {
        var dto = await plans.UpdateRevisionAsync(code, revisionId, request, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPost("{code}/revisions/{revisionId:int}/submit")]
    [RequireAnyPermission("purchasing.plans.submit", "purchasing.factory.update")]
    public async Task<ActionResult<PurchasePlanRevisionDto>> SubmitRevision(
        string code, int revisionId, CancellationToken ct)
    {
        var dto = await plans.SubmitRevisionAsync(code, revisionId, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPost("{code}/revisions/{revisionId:int}/approve-l1")]
    [RequirePermission("purchasing.plans.approve_l1")]
    public async Task<ActionResult<PurchasePlanRevisionDto>> ApproveRevisionL1(
        string code, int revisionId, CancellationToken ct)
    {
        var dto = await plans.ApproveRevisionL1Async(code, revisionId, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPost("{code}/revisions/{revisionId:int}/approve-l2")]
    [RequirePermission("purchasing.plans.approve_l2")]
    public async Task<ActionResult<PurchasePlanRevisionDto>> ApproveRevisionL2(
        string code, int revisionId, CancellationToken ct)
    {
        var dto = await plans.ApproveRevisionL2Async(code, revisionId, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpPost("{code}/revisions/{revisionId:int}/reject")]
    [RequirePermission("purchasing.plans.reject")]
    public async Task<ActionResult<PurchasePlanRevisionDto>> RejectRevision(
        string code, int revisionId, [FromBody] RejectPurchasePlanRevisionRequest? request, CancellationToken ct)
    {
        var dto = await plans.RejectRevisionAsync(code, revisionId, request?.Reason, ct);
        return dto is null ? NotFound() : Ok(dto);
    }

    [HttpDelete("{code}/revisions/{revisionId:int}")]
    [RequireAnyPermission("purchasing.plans.update", "purchasing.factory.update")]
    public async Task<IActionResult> DeleteRevision(
        string code, int revisionId, CancellationToken ct)
    {
        var ok = await plans.DeleteRevisionAsync(code, revisionId, ct);
        return ok ? NoContent() : NotFound();
    }

    [HttpGet("import/template")]
    [RequireAnyPermission("purchasing.plans.create", "purchasing.factory.create")]
    public IActionResult DownloadImportTemplate()
    {
        var bytes = importService.BuildImportTemplate();
        return File(
            bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "Mau_import_KHMH.xlsx");
    }

    [HttpPost("import/preview")]
    [RequireAnyPermission("purchasing.plans.import", "purchasing.factory.create")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(20_000_000)]
    public async Task<ActionResult<PurchasePlanImportPreviewDto>> ImportPreview(
        IFormFile file,
        [FromForm] string projectCode,
        CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return BadRequest("File Excel là bắt buộc.");

        await using var stream = file.OpenReadStream();
        // ClosedXML reads the stream synchronously; copy to memory so async dispose is safe.
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        ms.Position = 0;

        var activeCodes = (await db.Materials.AsNoTracking()
            .Where(m => m.DeletedAt == null && m.IsActive)
            .Select(m => m.MaterialCode)
            .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Ok(importService.Preview(ms, projectCode, activeCodes));
    }

    [HttpPost("import/confirm")]
    [RequireAnyPermission("purchasing.plans.import", "purchasing.factory.create")]
    public async Task<ActionResult<PurchasePlanDetailDto>> ImportConfirm(
        [FromBody] ConfirmPurchasePlanImportRequest request, CancellationToken ct)
    {
        var created = await plans.ConfirmImportAsync(request, ct);
        return CreatedAtAction(nameof(GetByCode), new { code = created.Code }, created);
    }
}
