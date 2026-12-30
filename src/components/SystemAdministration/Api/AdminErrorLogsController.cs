using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Dtos.Admin;
using NamViet.ERP.Api.Infrastructure.Authorization;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Api.Controllers.Admin;

[ApiController]
[Route("api/admin/error-logs")]
[Authorize]
public class AdminErrorLogsController(
    IdentityDbContext identityDb,
    ICurrentUser currentUser) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<AdminErrorLogPagedResponse>> List(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? search = null,
        [FromQuery] string? errorCode = null,
        [FromQuery] bool? isResolved = null,
        CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        var (normalizedPage, normalizedPageSize) = Paging.Normalize(page, pageSize, 100);
        IQueryable<SystemErrorLog> baseQuery = identityDb.SystemErrorLogs.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(errorCode))
        {
            var code = errorCode.Trim();
            baseQuery = baseQuery.Where(x => x.ErrorCode == code);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var folded = VietnameseTextSearch.Fold(search);
            if (folded.Length > 0)
            {
                baseQuery = baseQuery.Where(x =>
                    VietnameseTextSearch.Fold(x.TraceId).Contains(folded)
                    || VietnameseTextSearch.Fold(x.ErrorCode).Contains(folded)
                    || VietnameseTextSearch.Fold(x.Title).Contains(folded)
                    || VietnameseTextSearch.Fold(x.UserMessage).Contains(folded)
                    || VietnameseTextSearch.Fold(x.RequestPath).Contains(folded)
                    || (x.UserName != null && VietnameseTextSearch.Fold(x.UserName).Contains(folded))
                    || (x.UserEmail != null && VietnameseTextSearch.Fold(x.UserEmail).Contains(folded)));
            }
        }

        var summaryTotal = await baseQuery.CountAsync(ct);
        var summaryResolved = await baseQuery.CountAsync(x => x.IsResolved, ct);
        var summaryUnresolved = summaryTotal - summaryResolved;

        var query = isResolved.HasValue
            ? baseQuery.Where(x => x.IsResolved == isResolved.Value)
            : baseQuery;

        var totalCount = isResolved.HasValue
            ? (isResolved.Value ? summaryResolved : summaryUnresolved)
            : summaryTotal;

        var items = await query
            .OrderByDescending(x => x.CreatedAt)
            .Skip(Paging.Skip(normalizedPage, normalizedPageSize))
            .Take(normalizedPageSize)
            .Select(x => new SystemErrorLogSummaryDto(
                x.Id,
                x.TraceId,
                x.ErrorCode,
                x.StatusCode,
                x.Title,
                x.UserMessage,
                x.HttpMethod,
                x.RequestPath,
                x.UserId,
                x.UserName,
                x.UserEmail,
                x.IsResolved,
                x.ResolvedAt,
                x.ResolvedByName,
                x.CreatedAt))
            .ToListAsync(ct);

        var totalPages = (int)Math.Ceiling((double)totalCount / normalizedPageSize);
        return Ok(new AdminErrorLogPagedResponse(
            items,
            totalCount,
            normalizedPage,
            normalizedPageSize,
            totalPages,
            new AdminErrorLogSummaryCountsDto(summaryTotal, summaryUnresolved, summaryResolved)));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<SystemErrorLogDetailDto>> GetById(Guid id, CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        var log = await identityDb.SystemErrorLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, ct);

        if (log is null)
            return NotFound();

        return Ok(ToDetailDto(log));
    }

    [HttpPost("{id:guid}/resolve")]
    public async Task<ActionResult<SystemErrorLogDetailDto>> Resolve(
        Guid id,
        [FromBody] ResolveSystemErrorLogRequest? request = null,
        CancellationToken ct = default)
    {
        if (!AdminRoleCheck.IsAdmin(currentUser, User))
            return Forbid();

        var log = await identityDb.SystemErrorLogs.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (log is null)
            return NotFound();

        var resolvedBy = !string.IsNullOrWhiteSpace(currentUser.Name)
            ? currentUser.Name.Trim()
            : !string.IsNullOrWhiteSpace(currentUser.Email)
                ? currentUser.Email.Trim()
                : "Admin";
        if (resolvedBy.Length > 200)
            resolvedBy = resolvedBy[..200];

        var rawNote = !string.IsNullOrWhiteSpace(request?.ResolutionNote)
            ? request!.ResolutionNote
            : request?.Note;
        var note = string.IsNullOrWhiteSpace(rawNote) ? null : rawNote.Trim();
        if (note is not null && note.Length > 1000)
            note = note[..1000];

        log.IsResolved = true;
        log.ResolvedAt = DateTime.UtcNow;
        log.ResolvedByName = resolvedBy;
        log.ResolutionNote = note;

        await identityDb.SaveChangesAsync(ct);

        return Ok(ToDetailDto(log));
    }

    private static SystemErrorLogDetailDto ToDetailDto(SystemErrorLog log) =>
        new(
            log.Id,
            log.TraceId,
            log.ErrorCode,
            log.StatusCode,
            log.Title,
            log.UserMessage,
            log.TechnicalDetail,
            log.ConstraintName,
            log.HttpMethod,
            log.RequestPath,
            log.UserId,
            log.UserName,
            log.UserEmail,
            log.StackTrace,
            log.IsResolved,
            log.ResolvedAt,
            log.ResolvedByName,
            log.ResolutionNote,
            log.CreatedAt);
}
