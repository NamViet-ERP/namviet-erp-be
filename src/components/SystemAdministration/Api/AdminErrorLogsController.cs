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
    public async Task<ActionResult<PagedResult<SystemErrorLogSummaryDto>>> List(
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
        IQueryable<SystemErrorLog> query = identityDb.SystemErrorLogs.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(errorCode))
        {
            var code = errorCode.Trim();
            query = query.Where(x => x.ErrorCode == code);
        }

        if (isResolved.HasValue)
        {
            query = query.Where(x => x.IsResolved == isResolved.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var folded = VietnameseTextSearch.Fold(search);
            if (folded.Length > 0)
            {
                query = query.Where(x =>
                    VietnameseTextSearch.Fold(x.TraceId).Contains(folded)
                    || VietnameseTextSearch.Fold(x.ErrorCode).Contains(folded)
                    || VietnameseTextSearch.Fold(x.Title).Contains(folded)
                    || VietnameseTextSearch.Fold(x.UserMessage).Contains(folded)
                    || VietnameseTextSearch.Fold(x.RequestPath).Contains(folded)
                    || (x.UserName != null && VietnameseTextSearch.Fold(x.UserName).Contains(folded))
                    || (x.UserEmail != null && VietnameseTextSearch.Fold(x.UserEmail).Contains(folded)));
            }
        }

        var totalCount = await query.CountAsync(ct);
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

        return Ok(PagedResult<SystemErrorLogSummaryDto>.Create(items, totalCount, normalizedPage, normalizedPageSize));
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

        var note = string.IsNullOrWhiteSpace(request?.Note) ? null : request!.Note.Trim();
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
