using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.SharedKernel.Time;

namespace NamViet.ERP.Api.Controllers.Purchasing;

/// <summary>
/// Kế hoạch hàng về — gộp từ Phiếu NK dự kiến, Đơn hàng (PO) và KHMH còn chờ nhận,
/// theo Ngày DK, gồm sắp về / đến hạn / quá hạn / chưa có ngày DK.
/// </summary>
[ApiController]
[Route("api/purchasing/arrival-plans")]
[Authorize]
public class ArrivalPlansController(
    WarehouseDbContext db,
    ICurrentUser currentUser,
    ProjectWarehouseAccessService projectAccess,
    IMaterialSortOrderService? materialSortOrder = null) : ControllerBase
{
    private IMaterialSortOrderService SortOrderService =>
        materialSortOrder ?? new MaterialSortOrderService(db, currentUser);
    /// <summary>Số ngày quá khứ tối đa vẫn hiện dòng quá hạn (cùng cửa sổ daysAhead về phía trước).</summary>
    private const int DefaultOverdueLookbackDays = 30;

    [HttpGet]
    [RequirePermission("purchasing.arrival_plans.view")]
    public async Task<ActionResult<ArrivalPlanListResponse>> List(
        [FromQuery] int? daysAhead = null,
        [FromQuery] int overdueLookbackDays = DefaultOverdueLookbackDays,
        [FromQuery] string? projectCode = null,
        [FromQuery] string? lineStatus = null,
        CancellationToken ct = default)
    {
        int? normalizedDaysAhead = daysAhead.HasValue ? Math.Clamp(daysAhead.Value, 0, 90) : null;
        overdueLookbackDays = Math.Clamp(overdueLookbackDays, 0, 180);
        var today = VietnamClock.Today;
        DateOnly? windowFrom = normalizedDaysAhead.HasValue ? today.AddDays(-overdueLookbackDays) : null;
        DateOnly? windowTo = normalizedDaysAhead.HasValue ? today.AddDays(normalizedDaysAhead.Value) : null;
        var canViewPrices = PriceVisibility.CanViewPrices(currentUser);

        var statusFilter = string.IsNullOrWhiteSpace(lineStatus) ? null : lineStatus.Trim().ToLowerInvariant();
        if (statusFilter is not null && !ArrivalPlanLineStatuses.All.Contains(statusFilter))
            return BadRequest("lineStatus phải là upcoming, due_today, overdue hoặc unscheduled.");

        var scoped = await projectAccess.GetScopedProjectCodesOrNullAsync(ct);
        if (scoped is not null && scoped.Count == 0)
        {
            return Ok(new ArrivalPlanListResponse(
                normalizedDaysAhead, overdueLookbackDays, today, windowFrom, windowTo, []));
        }

        var rows = await ArrivalPlanQueryHelper.LoadOpenArrivalLinesAsync(db, projectCode, scoped, ct);
        var sortPlan = await SortOrderService.GetSortPlanAsync(ct);

        IEnumerable<ArrivalPlanCandidateRow> windowed = rows;
        if (windowFrom.HasValue && windowTo.HasValue)
        {
            windowed = windowed.Where(r =>
                r.ExpectedDeliveryDate.HasValue
                && r.ExpectedDeliveryDate.Value >= windowFrom.Value
                && r.ExpectedDeliveryDate.Value <= windowTo.Value);
        }

        var projects = windowed
            .GroupBy(r => r.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var lines = g.Select(r =>
                {
                    var status = ArrivalPlanLineStatuses.FromExpectedDate(r.ExpectedDeliveryDate, today);
                    var delayDays = status == ArrivalPlanLineStatuses.Overdue && r.ExpectedDeliveryDate.HasValue
                        ? today.DayNumber - r.ExpectedDeliveryDate.Value.DayNumber
                        : (int?)null;

                    return new ArrivalPlanLineDto(
                        r.LineId,
                        r.PlanCode,
                        r.MaterialCode,
                        r.ProductName,
                        r.Unit,
                        r.Quantity,
                        r.OrderedQty,
                        r.ReceivedQty,
                        r.RemainingQty,
                        r.ExpectedDeliveryDate,
                        r.PurchaseSupplierName,
                        canViewPrices ? r.UnitPrice : null,
                        status,
                        r.PoCode,
                        r.PendingReceiptCode,
                        r.SourceType,
                        delayDays);
                })
                .Where(l => statusFilter is null || l.LineStatus == statusFilter)
                .OrderBy(l => l.ExpectedDeliveryDate ?? DateOnly.MaxValue)
                .ThenBy(l => l.MaterialCode, Comparer<string?>.Create((a, b) => sortPlan.CompareCodes(a, b)))
                .ThenBy(l => l.PlanCode)
                .ThenBy(l => l.LineId)
                .ToList();

                if (lines.Count == 0)
                    return null;

                var earliest = lines
                    .Where(l => l.ExpectedDeliveryDate.HasValue)
                    .Select(l => l.ExpectedDeliveryDate)
                    .Min();

                return new ArrivalPlanProjectDto(
                    g.Key,
                    g.First().ProjectName,
                    HasArrivalInWindow: lines.Any(l => l.ExpectedDeliveryDate.HasValue),
                    EarliestExpectedDate: earliest,
                    LineCount: lines.Count,
                    TotalRemainingQty: lines.Sum(l => l.RemainingQty),
                    UpcomingCount: lines.Count(l => l.LineStatus == ArrivalPlanLineStatuses.Upcoming),
                    DueTodayCount: lines.Count(l => l.LineStatus == ArrivalPlanLineStatuses.DueToday),
                    OverdueCount: lines.Count(l => l.LineStatus == ArrivalPlanLineStatuses.Overdue),
                    Lines: lines,
                    UnscheduledCount: lines.Count(l => l.LineStatus == ArrivalPlanLineStatuses.Unscheduled));
            })
            .Where(p => p is not null)
            .Select(p => p!)
            .OrderBy(p => p.EarliestExpectedDate ?? DateOnly.MaxValue)
            .ThenBy(p => p.ProjectCode)
            .ToList();

        return Ok(new ArrivalPlanListResponse(
            normalizedDaysAhead, overdueLookbackDays, today, windowFrom, windowTo, projects));
    }
}
