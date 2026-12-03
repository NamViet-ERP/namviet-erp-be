using System.Security.Claims;
using System.Text.Json;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NamViet.ERP.Api.Application.Services.Purchasing;
using NamViet.ERP.Api.Application.Services.Shared;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Middleware;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Common;

namespace NamViet.ERP.Tests.Middleware;

public class ExceptionMiddlewareTests
{
    private static readonly IHostEnvironment TestEnv = new TestHostEnvironment();

    [Fact]
    public async Task Stocktake_freeze_conflict_exposes_safe_detail()
    {
        const string detail =
            "Kho dự án DA-TEST đang đóng băng kiểm kê (phiếu KK-001). " +
            "Hãy mở băng hoặc duyệt/hủy phiếu kiểm kê trước khi nhập, xuất, chuyển hoặc hoàn trả vật tư.";

        var context = await InvokeAsync(new StocktakeFreezeConflictException(detail));
        using var problem = await ReadProblemAsync(context);

        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        Assert.Equal("application/problem+json", context.Response.ContentType);
        Assert.Equal("Kho đang đóng băng kiểm kê", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(detail, problem.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Arbitrary_invalid_operation_is_server_error_and_masked()
    {
        const string unsafeDetail = "Internal workflow state and sensitive identifier.";

        var context = await InvokeAsync(new InvalidOperationException(unsafeDetail));
        using var problem = await ReadProblemAsync(context);
        var detail = problem.RootElement.GetProperty("detail").GetString();

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("Đã xảy ra lỗi, vui lòng thử lại sau.", detail);
        Assert.DoesNotContain(unsafeDetail, detail);
    }

    [Fact]
    public async Task Domain_rule_exception_exposes_safe_vietnamese_detail()
    {
        const string detail = "Đơn giá phải lớn hơn 0.";

        var context = await InvokeAsync(new DomainRuleException(detail));
        using var problem = await ReadProblemAsync(context);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, context.Response.StatusCode);
        Assert.Equal("Thao tác không hợp lệ", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(detail, problem.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Transient_failure_returns_safe_vietnamese_503()
    {
        const string unsafeDetail =
            "An exception has been raised that is likely due to a transient failure. " +
            "Host=postgres;Username=erp_admin";

        var context = await InvokeAsync(new InvalidOperationException(unsafeDetail));
        using var problem = await ReadProblemAsync(context);
        var detail = problem.RootElement.GetProperty("detail").GetString() ?? string.Empty;
        var title = problem.RootElement.GetProperty("title").GetString() ?? string.Empty;

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
        Assert.Equal("Hệ thống tạm gián đoạn", title);
        Assert.Contains("báo quản trị viên", detail);
        Assert.DoesNotContain("transient failure", detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("postgres", detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("erp_admin", detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(unsafeDetail, detail);
    }

    [Fact]
    public async Task Forbidden_exception_returns_403_with_vietnamese_detail()
    {
        const string detail = "Bạn không được gán phụ trách kho dự án 'DA-01'.";

        var context = await InvokeAsync(new ForbiddenException(detail));
        using var problem = await ReadProblemAsync(context);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.Equal("Không đủ quyền", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(detail, problem.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Unauthorized_access_still_returns_401()
    {
        var writer = new RecordingErrorLogWriter();
        var context = await InvokeAsync(new UnauthorizedAccessException("token"), writer);
        using var problem = await ReadProblemAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.Equal("Không có quyền truy cập", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal("ERR_UNAUTHORIZED", problem.RootElement.GetProperty("errorCode").GetString());
        Assert.Matches(@"^ERR-\d{4}-[0-9A-F]{4}$", problem.RootElement.GetProperty("traceId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("hint").GetString()));
        Assert.Empty(writer.Entries);
    }

    [Theory]
    [InlineData("IX_project_inventory_ProjectCode_MaterialCode", "project_inventory", "ERR_DB_DUPLICATE_PROJECT_INVENTORY")]
    [InlineData("IX_warehouse_inventory_WarehouseId_MaterialCode", "warehouse_inventory", "ERR_DB_DUPLICATE_WAREHOUSE_INVENTORY")]
    [InlineData("PK_warehouse_transactions", "warehouse_transactions", "ERR_DB_DUPLICATE_TICKET")]
    [InlineData("PK_purchase_plans", "purchase_plans", "ERR_DB_DUPLICATE_PLAN")]
    [InlineData("PK_purchase_orders", "purchase_orders", "ERR_DB_DUPLICATE_PO")]
    [InlineData("PK_materials", "materials", "ERR_DB_DUPLICATE_MATERIAL")]
    [InlineData("IX_suppliers_SupplierCode", "suppliers", "ERR_DB_DUPLICATE_SUPPLIER")]
    [InlineData("PK_projects", "projects", "ERR_DB_DUPLICATE_PROJECT")]
    [InlineData("UserNameIndex", "users", "ERR_DB_DUPLICATE_USER")]
    [InlineData("IX_some_other_table_Code", "some_other_table", "ERR_DB_DUPLICATE")]
    public async Task Postgres_unique_violation_23505_maps_constraint_to_specific_error_code_and_logs(
        string constraintName,
        string tableName,
        string expectedErrorCode)
    {
        var pgEx = new FakePostgresException(
            $"23505: duplicate key value violates unique constraint \"{constraintName}\"",
            sqlState: "23505",
            constraintName: constraintName,
            tableName: tableName);
        var dbEx = new DbUpdateException("An error occurred while saving the entity changes.", pgEx);

        var writer = new RecordingErrorLogWriter();
        var context = await InvokeAsync(dbEx, writer, withUser: true);
        using var problem = await ReadProblemAsync(context);

        Assert.Equal(StatusCodes.Status409Conflict, context.Response.StatusCode);
        Assert.Equal("Dữ liệu trùng lặp", problem.RootElement.GetProperty("title").GetString());
        Assert.Equal(expectedErrorCode, problem.RootElement.GetProperty("errorCode").GetString());
        var traceId = problem.RootElement.GetProperty("traceId").GetString();
        Assert.Matches(@"^ERR-\d{4}-[0-9A-F]{4}$", traceId);
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("hint").GetString()));
        Assert.DoesNotContain("23505", problem.RootElement.GetProperty("detail").GetString());

        var logged = Assert.Single(writer.Entries);
        Assert.Equal(traceId, logged.TraceId);
        Assert.Equal(expectedErrorCode, logged.ErrorCode);
        Assert.Equal(StatusCodes.Status409Conflict, logged.StatusCode);
        Assert.Equal(constraintName, logged.ConstraintName);
        Assert.Equal("/api/test", logged.RequestPath);
        Assert.Equal("POST", logged.HttpMethod);
        Assert.NotNull(logged.UserId);
        Assert.Equal("Nguyễn Văn A", logged.UserName);
        Assert.Equal("a@namviet.vn", logged.UserEmail);
        Assert.Contains("23505", logged.TechnicalDetail);
    }

    [Fact]
    public async Task Postgres_foreign_key_violation_23503_maps_to_400_with_error_code_and_logs()
    {
        var pgEx = new FakePostgresException(
            "23503: insert or update on table \"warehouse_transaction_items\" violates foreign key constraint \"FK_warehouse_transaction_items_materials_MaterialCode\"",
            sqlState: "23503",
            constraintName: "FK_warehouse_transaction_items_materials_MaterialCode",
            tableName: "warehouse_transaction_items");
        var dbEx = new DbUpdateException("FK error", pgEx);

        var writer = new RecordingErrorLogWriter();
        var context = await InvokeAsync(dbEx, writer);
        using var problem = await ReadProblemAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal("ERR_DB_FOREIGN_KEY", problem.RootElement.GetProperty("errorCode").GetString());
        Assert.Contains("Vật tư", problem.RootElement.GetProperty("detail").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("hint").GetString()));
        Assert.Single(writer.Entries);
    }

    [Fact]
    public async Task Postgres_not_null_violation_23502_maps_to_400_with_column_name_and_logs()
    {
        var pgEx = new FakePostgresException(
            "23502: null value in column \"ProjectCode\" violates not-null constraint",
            sqlState: "23502",
            constraintName: null,
            tableName: "purchase_estimates",
            columnName: "ProjectCode");
        var dbEx = new DbUpdateException("Not null error", pgEx);

        var writer = new RecordingErrorLogWriter();
        var context = await InvokeAsync(dbEx, writer);
        using var problem = await ReadProblemAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal("ERR_DB_NOT_NULL", problem.RootElement.GetProperty("errorCode").GetString());
        Assert.Contains("ProjectCode", problem.RootElement.GetProperty("detail").GetString());
        Assert.Single(writer.Entries);
    }

    [Fact]
    public async Task Unhandled_500_logs_technical_detail_and_trace_id_while_masking_response()
    {
        var writer = new RecordingErrorLogWriter();
        var context = await InvokeAsync(new InvalidOperationException("Sensitive internal state XYZ"), writer);
        using var problem = await ReadProblemAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("ERR_UNHANDLED_500", problem.RootElement.GetProperty("errorCode").GetString());
        var traceId = problem.RootElement.GetProperty("traceId").GetString();
        Assert.Matches(@"^ERR-\d{4}-[0-9A-F]{4}$", traceId);
        Assert.Contains("TraceId", problem.RootElement.GetProperty("hint").GetString());

        var logged = Assert.Single(writer.Entries);
        Assert.Equal(traceId, logged.TraceId);
        Assert.Contains("Sensitive internal state XYZ", logged.TechnicalDetail);
    }

    [Fact]
    public async Task Routine_403_and_404_are_not_persisted_to_error_log()
    {
        var writer = new RecordingErrorLogWriter();

        await InvokeAsync(new ForbiddenException("Không có quyền."), writer);
        await InvokeAsync(new KeyNotFoundException("Missing"), writer);

        Assert.Empty(writer.Entries);
    }

    [Fact]
    public async Task Error_log_writer_failure_never_breaks_http_error_response()
    {
        var context = await InvokeAsync(new InvalidOperationException("Boom"), new ThrowingErrorLogWriter());
        using var problem = await ReadProblemAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("ERR_UNHANDLED_500", problem.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task SystemErrorLogWriter_gracefully_noops_when_db_is_unavailable_or_non_relational()
    {
        var services = new ServiceCollection();
        services.AddDbContext<IdentityDbContext>(opt => opt.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        await using var provider = services.BuildServiceProvider();

        var writer = new SystemErrorLogWriter(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SystemErrorLogWriter>.Instance);

        await writer.WriteAsync(new SystemErrorLogWriteRequest(
            "ERR-1203-ABCD",
            "ERR_UNHANDLED_500",
            500,
            "Lỗi hệ thống",
            "Đã xảy ra lỗi.",
            "InvalidOperationException: Boom",
            null,
            "POST",
            "/api/test",
            null,
            null,
            null,
            "stack"));

        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        Assert.Empty(await db.SystemErrorLogs.ToListAsync());
    }

    [Fact]
    public async Task SystemErrorLogWriter_persists_to_relational_db_and_truncates_safely()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContext<IdentityDbContext>(opt => opt.UseSqlite(conn));
        await using var provider = services.BuildServiceProvider();

        using (var initScope = provider.CreateScope())
        {
            var initDb = initScope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            await initDb.Database.EnsureCreatedAsync();
        }

        var writer = new SystemErrorLogWriter(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SystemErrorLogWriter>.Instance);

        var longDetail = new string('X', 5000);
        await writer.WriteAsync(new SystemErrorLogWriteRequest(
            "ERR-1203-CAFE",
            "ERR_UNHANDLED_500",
            500,
            "Lỗi hệ thống",
            "Đã xảy ra lỗi, vui lòng thử lại sau.",
            longDetail,
            "IX_test_constraint",
            "PUT",
            "/api/wms/imports/NK-001/approve",
            Guid.NewGuid(),
            "Trần Văn C",
            "c@namviet.vn",
            new string('S', 10000)));

        using var verifyScope = provider.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var saved = await verifyDb.SystemErrorLogs.SingleAsync();
        Assert.Equal("ERR-1203-CAFE", saved.TraceId);
        Assert.Equal(4000, saved.TechnicalDetail.Length);
        Assert.Equal(8000, saved.StackTrace!.Length);
        Assert.Equal("IX_test_constraint", saved.ConstraintName);
        Assert.False(saved.IsResolved);
    }

    [Fact]
    public async Task All_domain_and_conflict_exceptions_assign_expected_error_codes_and_persistence()
    {
        var writer = new RecordingErrorLogWriter();

        var valEx = new ValidationException([new ValidationFailure("Code", "Mã là bắt buộc.")]);
        using (var valProblem = await ReadProblemAsync(await InvokeAsync(valEx, writer)))
        {
            Assert.Equal("ERR_VALIDATION", valProblem.RootElement.GetProperty("errorCode").GetString());
        }

        using (var concProblem = await ReadProblemAsync(await InvokeAsync(new ConcurrencyConflictException(), writer)))
        {
            Assert.Equal("ERR_CONCURRENCY", concProblem.RootElement.GetProperty("errorCode").GetString());
        }

        using (var freezeProblem = await ReadProblemAsync(await InvokeAsync(new StocktakeFreezeConflictException("Đang kiểm kê"), writer)))
        {
            Assert.Equal("ERR_FREEZE_CONFLICT", freezeProblem.RootElement.GetProperty("errorCode").GetString());
        }

        using (var poProblem = await ReadProblemAsync(await InvokeAsync(new PurchasingConflictException("PO đã đóng"), writer)))
        {
            Assert.Equal("ERR_PURCHASING_CONFLICT", poProblem.RootElement.GetProperty("errorCode").GetString());
        }

        using (var ruleProblem = await ReadProblemAsync(await InvokeAsync(new DomainRuleException("Số lượng không hợp lệ"), writer)))
        {
            Assert.Equal("ERR_DOMAIN_RULE", ruleProblem.RootElement.GetProperty("errorCode").GetString());
        }

        using (var forbiddenProblem = await ReadProblemAsync(await InvokeAsync(new ForbiddenException("Cấm"), writer)))
        {
            Assert.Equal("ERR_FORBIDDEN", forbiddenProblem.RootElement.GetProperty("errorCode").GetString());
        }

        using (var notFoundProblem = await ReadProblemAsync(await InvokeAsync(new KeyNotFoundException("Not found"), writer)))
        {
            Assert.Equal("ERR_NOT_FOUND", notFoundProblem.RootElement.GetProperty("errorCode").GetString());
        }

        // Only 409/422 persisted (4): Concurrency, Freeze, Purchasing, DomainRule. Validation/403/404 skipped.
        Assert.Equal(4, writer.Entries.Count);
        Assert.Equal(
            ["ERR_CONCURRENCY", "ERR_FREEZE_CONFLICT", "ERR_PURCHASING_CONFLICT", "ERR_DOMAIN_RULE"],
            writer.Entries.Select(e => e.ErrorCode).ToArray());
    }

    private static async Task<DefaultHttpContext> InvokeAsync(
        Exception exception,
        ISystemErrorLogWriter? writer = null,
        bool withUser = false)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/test";
        context.Response.Body = new MemoryStream();

        if (withUser)
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim("name", "Nguyễn Văn A"),
                new Claim(ClaimTypes.Email, "a@namviet.vn"),
            ], "TestAuth"));
        }

        var middleware = new ExceptionMiddleware(
            _ => Task.FromException(exception),
            NullLogger<ExceptionMiddleware>.Instance,
            TestEnv,
            writer);

        await middleware.InvokeAsync(context);
        return context;
    }

    private static async Task<JsonDocument> ReadProblemAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }

    private sealed class RecordingErrorLogWriter : ISystemErrorLogWriter
    {
        public List<SystemErrorLogWriteRequest> Entries { get; } = [];

        public Task WriteAsync(SystemErrorLogWriteRequest request, CancellationToken ct = default)
        {
            Entries.Add(request);
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingErrorLogWriter : ISystemErrorLogWriter
    {
        public Task WriteAsync(SystemErrorLogWriteRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException("DB down");
    }

    private sealed class FakePostgresException(
        string message,
        string sqlState,
        string? constraintName = null,
        string? tableName = null,
        string? columnName = null) : Exception(message)
    {
        public string SqlState { get; } = sqlState;
        public string? ConstraintName { get; } = constraintName;
        public string? TableName { get; } = tableName;
        public string? ColumnName { get; } = columnName;
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
