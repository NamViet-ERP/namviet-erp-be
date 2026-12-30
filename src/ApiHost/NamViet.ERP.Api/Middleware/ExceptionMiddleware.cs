using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Api.Middleware;

public class ExceptionMiddleware(
    RequestDelegate next,
    ILogger<ExceptionMiddleware> logger,
    IHostEnvironment env,
    ISystemErrorLogWriter? errorLogWriter = null)
{
    private static readonly JsonSerializerOptions ProblemJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly Regex ConstraintNameRegex =
        new(@"constraint\s+""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public async Task InvokeAsync(HttpContext ctx)
    {
        try
        {
            await next(ctx);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            logger.LogDebug(
                "Request cancelled by client for {Method} {Path}",
                ctx.Request.Method,
                ctx.Request.Path);
        }
        catch (Exception ex)
        {
            if (ctx.Response.HasStarted)
            {
                logger.LogWarning(
                    ex,
                    "Exception after response started for {Method} {Path}",
                    ctx.Request.Method,
                    ctx.Request.Path);
                throw;
            }

            if (IsExpectedClientError(ex) && !IsTransientFailure(ex))
                logger.LogWarning(ex, "Request failed for {Method} {Path}", ctx.Request.Method, ctx.Request.Path);
            else
                logger.LogError(ex, "Unhandled exception for {Method} {Path}", ctx.Request.Method, ctx.Request.Path);

            await HandleExceptionAsync(ctx, ex, env.IsDevelopment());
        }
    }

    private static bool IsExpectedClientError(Exception ex) =>
        ex is ValidationException
            or UnauthorizedAccessException
            or ForbiddenException
            or KeyNotFoundException
            or ConcurrencyConflictException
            or StocktakeFreezeConflictException
            or PurchasingConflictException
            or DomainRuleException;

    private static bool IsTransientFailure(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var sqlState = ReadStringProperty(current, "SqlState");
            if (!string.IsNullOrEmpty(sqlState)
                && (sqlState.StartsWith("22", StringComparison.Ordinal)
                    || sqlState.StartsWith("23", StringComparison.Ordinal)
                    || sqlState.StartsWith("42", StringComparison.Ordinal)))
            {
                return false;
            }

            var message = current.Message ?? string.Empty;
            if (message.Contains("22001", StringComparison.Ordinal)
                || message.Contains("22003", StringComparison.Ordinal)
                || message.Contains("23505", StringComparison.Ordinal)
                || message.Contains("23503", StringComparison.Ordinal)
                || message.Contains("23502", StringComparison.Ordinal)
                || message.Contains("42703", StringComparison.Ordinal))
            {
                return false;
            }

            var typeName = current.GetType().FullName ?? current.GetType().Name;
            if (typeName.Contains("Npgsql", StringComparison.OrdinalIgnoreCase)
                || typeName.Contains("Postgres", StringComparison.OrdinalIgnoreCase)
                || typeName.Contains("SqlException", StringComparison.OrdinalIgnoreCase)
                || typeName.Contains("DbException", StringComparison.OrdinalIgnoreCase)
                || typeName.Contains("TimeoutException", StringComparison.OrdinalIgnoreCase)
                || message.Contains("transient failure", StringComparison.OrdinalIgnoreCase)
                || message.Contains("the database is not currently available", StringComparison.OrdinalIgnoreCase)
                || message.Contains("timeout expired", StringComparison.OrdinalIgnoreCase)
                || message.Contains("could not connect", StringComparison.OrdinalIgnoreCase)
                || message.Contains("connection refused", StringComparison.OrdinalIgnoreCase)
                || message.Contains("server closed the connection", StringComparison.OrdinalIgnoreCase)
                || message.Contains("the connection pool has been exhausted", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static MappedError MapException(Exception ex, bool isDevelopment, out DbErrorInfo? dbInfo)
    {
        dbInfo = ExtractDbErrorInfo(ex);

        if (IsTransientFailure(ex))
        {
            return new MappedError(
                StatusCodes.Status503ServiceUnavailable,
                "Hệ thống tạm gián đoạn",
                "Hệ thống đang tạm gián đoạn. Thử lại sau 1-2 phút. Nếu vẫn lỗi, báo quản trị viên.",
                "ERR_TRANSIENT_DB",
                "Đợi 1-2 phút rồi thử lại; nếu vẫn lỗi hãy báo quản trị viên kèm mã tra cứu.",
                IsDbError: true,
                ConstraintName: dbInfo?.ConstraintName);
        }

        if (ex is DbUpdateException dbUpdateEx && dbInfo is not null)
        {
            var mappedDb = MapDbUpdateException(dbUpdateEx, dbInfo);
            if (mappedDb is not null)
                return mappedDb;
        }

        return ex switch
        {
            ValidationException ve => new MappedError(
                StatusCodes.Status400BadRequest,
                "Dữ liệu không hợp lệ",
                string.Join("; ", ve.Errors.Select(e => e.ErrorMessage)),
                "ERR_VALIDATION",
                "Kiểm tra lại các trường dữ liệu bị báo lỗi và thử lại."),
            DbUpdateException dbEx when SequentialCodeHelper.IsUniqueViolation(dbEx) =>
                MapUniqueViolation(dbInfo?.ConstraintName, dbInfo?.TableName, dbInfo?.DetailMessage ?? dbEx.InnerException?.Message ?? dbEx.Message),
            ForbiddenException => new MappedError(
                StatusCodes.Status403Forbidden,
                "Không đủ quyền",
                string.IsNullOrWhiteSpace(ex.Message)
                    ? "Bạn không có quyền thực hiện thao tác này."
                    : ex.Message,
                "ERR_FORBIDDEN",
                "Liên hệ quản trị viên nếu bạn cần được cấp quyền cho thao tác này."),
            UnauthorizedAccessException => new MappedError(
                StatusCodes.Status401Unauthorized,
                "Không có quyền truy cập",
                "Yêu cầu xác thực không hợp lệ.",
                "ERR_UNAUTHORIZED",
                "Phiên đăng nhập đã hết hạn hoặc không hợp lệ. Vui lòng đăng nhập lại."),
            KeyNotFoundException => new MappedError(
                StatusCodes.Status404NotFound,
                "Không tìm thấy dữ liệu",
                "Không tìm thấy tài nguyên được yêu cầu.",
                "ERR_NOT_FOUND",
                "Kiểm tra lại mã đối tượng hoặc tải lại danh sách để xác nhận dữ liệu còn tồn tại."),
            ConcurrencyConflictException => new MappedError(
                StatusCodes.Status409Conflict,
                "Xung đột cập nhật",
                "Dữ liệu đã thay đổi. Vui lòng tải lại và thử lại.",
                "ERR_CONCURRENCY",
                "Tải lại trang hoặc dữ liệu mới nhất rồi thực hiện lại thao tác."),
            StocktakeFreezeConflictException => new MappedError(
                StatusCodes.Status409Conflict,
                "Kho đang đóng băng kiểm kê",
                ex.Message,
                "ERR_FREEZE_CONFLICT",
                "Mở băng kiểm kê hoặc duyệt/hủy phiếu kiểm kê đang mở trước khi thao tác."),
            PurchasingConflictException => new MappedError(
                StatusCodes.Status409Conflict,
                "Xung đột mua hàng",
                ex.Message,
                "ERR_PURCHASING_CONFLICT",
                "Tải lại trạng thái chứng từ mua hàng và kiểm tra lại điều kiện thực hiện."),
            DomainRuleException => new MappedError(
                StatusCodes.Status422UnprocessableEntity,
                "Thao tác không hợp lệ",
                ex.Message,
                "ERR_DOMAIN_RULE",
                "Kiểm tra lại điều kiện nghiệp vụ theo thông báo chi tiết."),
            OperationCanceledException => new MappedError(
                StatusCodes.Status503ServiceUnavailable,
                "Yêu cầu bị gián đoạn",
                "Yêu cầu chưa thể hoàn tất.",
                "ERR_TRANSIENT_DB",
                "Thử lại thao tác sau giây lát."),
            _ => new MappedError(
                StatusCodes.Status500InternalServerError,
                "Lỗi hệ thống",
                isDevelopment
                    ? $"{ex.GetType().Name}: {ex.Message}" +
                      (ex.InnerException is null ? "" : $" | Inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}")
                    : "Đã xảy ra lỗi, vui lòng thử lại sau.",
                "ERR_UNHANDLED_500",
                "Gửi mã lỗi tra cứu (TraceId) cho quản trị viên để kiểm tra nhật ký hệ thống.",
                ConstraintName: dbInfo?.ConstraintName)
        };
    }

    private static MappedError? MapDbUpdateException(DbUpdateException dbEx, DbErrorInfo info)
    {
        var sqlState = info.SqlState;
        var msg = info.DetailMessage ?? dbEx.InnerException?.Message ?? dbEx.Message;

        if (string.Equals(sqlState, "23505", StringComparison.Ordinal)
            || (sqlState is null && SequentialCodeHelper.IsUniqueViolation(dbEx)))
        {
            return MapUniqueViolation(info.ConstraintName, info.TableName, msg);
        }

        if (string.Equals(sqlState, "23503", StringComparison.Ordinal)
            || (sqlState is null && msg.Contains("23503", StringComparison.Ordinal)))
        {
            return MapForeignKeyViolation(info.ConstraintName, info.TableName, msg);
        }

        if (string.Equals(sqlState, "23502", StringComparison.Ordinal)
            || (sqlState is null && msg.Contains("23502", StringComparison.Ordinal)))
        {
            return MapNotNullViolation(info.ConstraintName, info.ColumnName);
        }

        if (string.Equals(sqlState, "22001", StringComparison.Ordinal)
            || (sqlState is null && msg.Contains("22001", StringComparison.Ordinal)))
        {
            return MapStringTruncationViolation(info.ConstraintName, info.ColumnName);
        }

        if (string.Equals(sqlState, "22003", StringComparison.Ordinal)
            || (sqlState is null && msg.Contains("22003", StringComparison.Ordinal)))
        {
            return MapNumericOverflowViolation(info.ConstraintName, info.ColumnName);
        }

        return null;
    }

    private static MappedError MapUniqueViolation(string? constraintName, string? tableName, string? message)
    {
        var search = $"{constraintName} {tableName} {message}".ToLowerInvariant();

        if (search.Contains("project_inventory", StringComparison.Ordinal))
        {
            return UniqueError(
                "ERR_DB_DUPLICATE_PROJECT_INVENTORY",
                "Vật tư này đã có bản ghi tồn kho trong dự án. Vui lòng thử lại thao tác.",
                "Tải lại dữ liệu tồn kho dự án và thử lại thao tác.",
                constraintName);
        }

        if (search.Contains("warehouse_inventory", StringComparison.Ordinal))
        {
            return UniqueError(
                "ERR_DB_DUPLICATE_WAREHOUSE_INVENTORY",
                "Vật tư này đã có bản ghi tồn kho trong kho. Vui lòng thử lại thao tác.",
                "Tải lại dữ liệu tồn kho và thử lại thao tác.",
                constraintName);
        }

        if (search.Contains("warehouse_transactions", StringComparison.Ordinal)
            || search.Contains("stocktakes", StringComparison.Ordinal)
            || search.Contains("purchase_defects", StringComparison.Ordinal)
            || search.Contains("purchase_warranty_claims", StringComparison.Ordinal)
            || search.Contains("ticketcode", StringComparison.Ordinal)
            || search.Contains("vouchercode", StringComparison.Ordinal))
        {
            return UniqueError(
                "ERR_DB_DUPLICATE_TICKET",
                "Mã phiếu đã tồn tại trong hệ thống. Vui lòng thử lại để sinh mã mới.",
                "Nhấn Lưu lại để hệ thống tự cấp mã phiếu mới.",
                constraintName);
        }

        if (search.Contains("purchase_plans", StringComparison.Ordinal)
            || search.Contains("purchase_plan_lines", StringComparison.Ordinal))
        {
            return UniqueError(
                "ERR_DB_DUPLICATE_PLAN",
                "Mã kế hoạch mua hàng hoặc dòng vật tư trong kế hoạch bị trùng.",
                "Kiểm tra lại mã kế hoạch hoặc số thứ tự dòng vật tư rồi thử lại.",
                constraintName);
        }

        if (search.Contains("purchase_orders", StringComparison.Ordinal)
            || search.Contains("purchase_payments", StringComparison.Ordinal)
            || search.Contains("purchase_contracts", StringComparison.Ordinal)
            || search.Contains("purchase_warranties", StringComparison.Ordinal)
            || search.Contains("purchase_estimates", StringComparison.Ordinal)
            || search.Contains("purchase_order_installments", StringComparison.Ordinal))
        {
            return UniqueError(
                "ERR_DB_DUPLICATE_PO",
                "Mã đơn mua hàng hoặc chứng từ mua hàng liên quan đã tồn tại.",
                "Kiểm tra lại mã đơn hàng, hợp đồng hoặc đợt thanh toán và thử lại.",
                constraintName);
        }

        if (search.Contains("materials", StringComparison.Ordinal)
            || search.Contains("material_categories", StringComparison.Ordinal)
            || search.Contains("material_units", StringComparison.Ordinal)
            || search.Contains("material_origins", StringComparison.Ordinal)
            || search.Contains("material_regions", StringComparison.Ordinal)
            || search.Contains("material_brands", StringComparison.Ordinal))
        {
            return UniqueError(
                "ERR_DB_DUPLICATE_MATERIAL",
                "Mã hoặc tên vật tư / danh mục vật tư đã tồn tại trong hệ thống.",
                "Vui lòng đổi mã hoặc tên khác chưa được sử dụng.",
                constraintName);
        }

        if (search.Contains("suppliers", StringComparison.Ordinal)
            || search.Contains("supplier_groups", StringComparison.Ordinal)
            || search.Contains("supplier_group_members", StringComparison.Ordinal)
            || search.Contains("supplier_evaluations", StringComparison.Ordinal)
            || search.Contains("supplier_delivery_evaluations", StringComparison.Ordinal))
        {
            return UniqueError(
                "ERR_DB_DUPLICATE_SUPPLIER",
                "Mã nhà cung cấp hoặc dữ liệu nhà cung cấp đã tồn tại trong hệ thống.",
                "Kiểm tra lại mã nhà cung cấp, nhóm hoặc kỳ đánh giá bị trùng.",
                constraintName);
        }

        if (search.Contains("projects", StringComparison.Ordinal)
            || search.Contains("project_warehouse_keepers", StringComparison.Ordinal)
            || search.Contains("consumable_quotas", StringComparison.Ordinal)
            || search.Contains("project_boms", StringComparison.Ordinal))
        {
            return UniqueError(
                "ERR_DB_DUPLICATE_PROJECT",
                "Mã dự án hoặc phân công/định mức trong dự án đã tồn tại.",
                "Kiểm tra lại mã dự án hoặc danh sách vật tư/thủ kho bị trùng.",
                constraintName);
        }

        if (search.Contains("users", StringComparison.Ordinal)
            || search.Contains("roles", StringComparison.Ordinal)
            || search.Contains("employees", StringComparison.Ordinal)
            || search.Contains("employeecode", StringComparison.Ordinal)
            || search.Contains("usernameindex", StringComparison.Ordinal)
            || search.Contains("emailindex", StringComparison.Ordinal)
            || search.Contains("rolenameindex", StringComparison.Ordinal))
        {
            return UniqueError(
                "ERR_DB_DUPLICATE_USER",
                "Email, mã nhân viên hoặc tên tài khoản/vai trò đã tồn tại trong hệ thống.",
                "Sử dụng email, mã nhân viên hoặc tên vai trò khác chưa tồn tại.",
                constraintName);
        }

        return UniqueError(
            "ERR_DB_DUPLICATE",
            "Dữ liệu bị trùng lặp với bản ghi đã có trong hệ thống.",
            "Kiểm tra lại mã hoặc giá trị duy nhất và thử lại.",
            constraintName);
    }

    private static MappedError UniqueError(string errorCode, string detail, string hint, string? constraintName) =>
        new(StatusCodes.Status409Conflict, "Dữ liệu trùng lặp", detail, errorCode, hint, IsDbError: true, ConstraintName: constraintName);

    private static MappedError MapForeignKeyViolation(string? constraintName, string? tableName, string? message)
    {
        var search = $"{constraintName} {tableName} {message}".ToLowerInvariant();
        string detail;

        if (search.Contains("material", StringComparison.Ordinal))
            detail = "Vật tư tham chiếu không tồn tại hoặc đã bị xóa khỏi hệ thống.";
        else if (search.Contains("project", StringComparison.Ordinal))
            detail = "Dự án tham chiếu không tồn tại hoặc đã bị xóa khỏi hệ thống.";
        else if (search.Contains("warehouse", StringComparison.Ordinal) && !search.Contains("transaction", StringComparison.Ordinal))
            detail = "Kho tham chiếu không tồn tại hoặc đã bị xóa khỏi hệ thống.";
        else if (search.Contains("supplier", StringComparison.Ordinal))
            detail = "Nhà cung cấp tham chiếu không tồn tại hoặc đã bị xóa khỏi hệ thống.";
        else if (search.Contains("purchase_order", StringComparison.Ordinal)
                 || search.Contains("purchase_plan", StringComparison.Ordinal)
                 || search.Contains("pocode", StringComparison.Ordinal)
                 || search.Contains("plancode", StringComparison.Ordinal))
            detail = "Đơn mua hàng hoặc kế hoạch mua hàng tham chiếu không tồn tại.";
        else if (search.Contains("warehouse_transaction", StringComparison.Ordinal)
                 || search.Contains("stocktake", StringComparison.Ordinal)
                 || search.Contains("ticketcode", StringComparison.Ordinal))
            detail = "Phiếu kho hoặc phiếu kiểm kê tham chiếu không tồn tại.";
        else if (search.Contains("employee", StringComparison.Ordinal)
                 || search.Contains("department", StringComparison.Ordinal)
                 || search.Contains("user", StringComparison.Ordinal))
            detail = "Nhân sự, tài khoản hoặc phòng ban tham chiếu không tồn tại.";
        else
            detail = "Dữ liệu tham chiếu không tồn tại hoặc đang được sử dụng ở chứng từ khác.";

        return new MappedError(
            StatusCodes.Status400BadRequest,
            "Dữ liệu không hợp lệ",
            detail,
            "ERR_DB_FOREIGN_KEY",
            "Kiểm tra lại mã đối tượng liên kết (vật tư, dự án, kho, nhà cung cấp) hoặc tải lại trang.",
            IsDbError: true,
            ConstraintName: constraintName);
    }

    private static MappedError MapNotNullViolation(string? constraintName, string? columnName)
    {
        var detail = string.IsNullOrWhiteSpace(columnName)
            ? "Một trường dữ liệu bắt buộc đang bị trống."
            : $"Trường dữ liệu bắt buộc '{columnName}' đang bị trống.";

        return new MappedError(
            StatusCodes.Status400BadRequest,
            "Thiếu dữ liệu bắt buộc",
            detail,
            "ERR_DB_NOT_NULL",
            "Vui lòng điền đầy đủ các trường bắt buộc trước khi lưu.",
            IsDbError: true,
            ConstraintName: constraintName);
    }

    private static MappedError MapStringTruncationViolation(string? constraintName, string? columnName)
    {
        var detail = string.IsNullOrWhiteSpace(columnName)
            ? "Giá trị văn bản vượt quá độ dài tối đa cho phép."
            : $"Giá trị tại trường '{columnName}' vượt quá độ dài tối đa cho phép.";

        return new MappedError(
            StatusCodes.Status400BadRequest,
            "Dữ liệu quá dài",
            detail,
            "ERR_DB_STRING_TOO_LONG",
            "Vui lòng rút gọn nội dung hoặc tên các trường trước khi lưu.",
            IsDbError: true,
            ConstraintName: constraintName);
    }

    private static MappedError MapNumericOverflowViolation(string? constraintName, string? columnName)
    {
        var detail = string.IsNullOrWhiteSpace(columnName)
            ? "Giá trị số vượt quá giới hạn cho phép của hệ thống."
            : $"Giá trị số tại trường '{columnName}' vượt quá giới hạn cho phép của hệ thống.";

        return new MappedError(
            StatusCodes.Status400BadRequest,
            "Giá trị số vượt giới hạn",
            detail,
            "ERR_DB_NUMERIC_OVERFLOW",
            "Vui lòng kiểm tra lại số lượng, đơn giá hoặc thành tiền trước khi lưu.",
            IsDbError: true,
            ConstraintName: constraintName);
    }

    private async Task HandleExceptionAsync(HttpContext ctx, Exception ex, bool isDevelopment)
    {
        var traceId = GenerateTraceId();
        var mapped = MapException(ex, isDevelopment, out var dbInfo);

        if (mapped.StatusCode >= StatusCodes.Status409Conflict
            || (mapped.StatusCode == StatusCodes.Status400BadRequest && mapped.IsDbError))
        {
            await PersistErrorLogAsync(ctx, ex, traceId, mapped, dbInfo);
        }

        ctx.Response.StatusCode = mapped.StatusCode;
        ctx.Response.ContentType = "application/problem+json";

        var problem = new ProblemDetails
        {
            Status = mapped.StatusCode,
            Title = mapped.Title,
            Detail = mapped.Detail,
            Instance = ctx.Request.Path
        };

        problem.Extensions["errorCode"] = mapped.ErrorCode;
        problem.Extensions["traceId"] = traceId;
        problem.Extensions["hint"] = mapped.Hint;

        if (ex is ValidationException ve)
        {
            problem.Extensions["errors"] = ve.Errors
                .GroupBy(e => e.PropertyName)
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(e => e.ErrorMessage).ToArray()
                );
        }

        await ctx.Response.WriteAsync(JsonSerializer.Serialize(problem, ProblemJsonOptions));
    }

    private async Task PersistErrorLogAsync(
        HttpContext ctx,
        Exception ex,
        string traceId,
        MappedError mapped,
        DbErrorInfo? dbInfo)
    {
        var writer = errorLogWriter ?? ctx.RequestServices?.GetService<ISystemErrorLogWriter>();
        if (writer is null)
            return;

        try
        {
            var user = ctx.User;
            Guid? userId = Guid.TryParse(
                user?.FindFirstValue(ClaimTypes.NameIdentifier) ?? user?.FindFirstValue("sub"),
                out var parsedUserId)
                ? parsedUserId
                : null;
            var userName = user?.FindFirstValue("name") ?? user?.Identity?.Name;
            var userEmail = user?.FindFirstValue(ClaimTypes.Email) ?? user?.FindFirstValue("email");

            var request = new SystemErrorLogWriteRequest(
                TraceId: traceId,
                ErrorCode: mapped.ErrorCode,
                StatusCode: mapped.StatusCode,
                Title: mapped.Title,
                UserMessage: mapped.Detail,
                TechnicalDetail: BuildTechnicalDetail(ex, dbInfo),
                ConstraintName: mapped.ConstraintName ?? dbInfo?.ConstraintName,
                HttpMethod: ctx.Request.Method,
                RequestPath: ctx.Request.Path.Value ?? "/",
                UserId: userId,
                UserName: userName,
                UserEmail: userEmail,
                StackTrace: ex.ToString());

            await writer.WriteAsync(request, CancellationToken.None);
        }
        catch (Exception logEx)
        {
            logger.LogWarning(logEx, "Unable to write SystemErrorLog {TraceId}", traceId);
        }
    }

    private static string GenerateTraceId() =>
        $"ERR-{DateTime.UtcNow:MMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";

    private static DbErrorInfo? ExtractDbErrorInfo(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            var sqlState = ReadStringProperty(current, "SqlState");
            var constraintName = ReadStringProperty(current, "ConstraintName");
            var tableName = ReadStringProperty(current, "TableName");
            var columnName = ReadStringProperty(current, "ColumnName");

            if (!string.IsNullOrEmpty(sqlState)
                || !string.IsNullOrEmpty(constraintName)
                || !string.IsNullOrEmpty(tableName)
                || !string.IsNullOrEmpty(columnName))
            {
                if (string.IsNullOrEmpty(constraintName) && !string.IsNullOrEmpty(current.Message))
                {
                    var match = ConstraintNameRegex.Match(current.Message);
                    if (match.Success)
                        constraintName = match.Groups[1].Value;
                }

                return new DbErrorInfo(sqlState, constraintName, tableName, columnName, current.Message);
            }
        }

        if (ex is DbUpdateException dbEx)
        {
            var innerMsg = dbEx.InnerException?.Message ?? dbEx.Message;
            var match = ConstraintNameRegex.Match(innerMsg);
            return new DbErrorInfo(null, match.Success ? match.Groups[1].Value : null, null, null, innerMsg);
        }

        return null;
    }

    private static string? ReadStringProperty(object instance, string propertyName) =>
        instance.GetType()
            .GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)
            ?.GetValue(instance) as string;

    private static string BuildTechnicalDetail(Exception ex, DbErrorInfo? dbInfo)
    {
        var sb = new StringBuilder();
        var depth = 0;
        for (var current = ex; current is not null && depth < 6; current = current.InnerException, depth++)
        {
            if (sb.Length > 0)
                sb.Append(" | Inner: ");
            sb.Append(current.GetType().FullName ?? current.GetType().Name);
            sb.Append(": ");
            sb.Append(current.Message);
        }

        if (dbInfo is not null)
        {
            var parts = new List<string>(4);
            if (!string.IsNullOrWhiteSpace(dbInfo.SqlState)) parts.Add($"SqlState={dbInfo.SqlState}");
            if (!string.IsNullOrWhiteSpace(dbInfo.TableName)) parts.Add($"Table={dbInfo.TableName}");
            if (!string.IsNullOrWhiteSpace(dbInfo.ColumnName)) parts.Add($"Column={dbInfo.ColumnName}");
            if (!string.IsNullOrWhiteSpace(dbInfo.ConstraintName)) parts.Add($"Constraint={dbInfo.ConstraintName}");
            if (parts.Count > 0)
            {
                sb.Append(" [");
                sb.Append(string.Join(", ", parts));
                sb.Append(']');
            }
        }

        return sb.ToString();
    }

    private sealed record DbErrorInfo(
        string? SqlState,
        string? ConstraintName,
        string? TableName,
        string? ColumnName,
        string? DetailMessage);

    private sealed record MappedError(
        int StatusCode,
        string Title,
        string Detail,
        string ErrorCode,
        string Hint,
        bool IsDbError = false,
        string? ConstraintName = null);
}
