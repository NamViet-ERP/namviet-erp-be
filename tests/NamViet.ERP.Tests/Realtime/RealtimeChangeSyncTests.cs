using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NamViet.ERP.Api.Hubs;
using NamViet.ERP.Api.Infrastructure.Realtime;
using NamViet.ERP.Api.Middleware;
using NamViet.ERP.Modules.Hr.Infrastructure;
using NamViet.ERP.Modules.Hr.Infrastructure.Persistence;
using NamViet.ERP.Modules.Identity.Domain.Entities;
using NamViet.ERP.Modules.Identity.Infrastructure;
using NamViet.ERP.Modules.Identity.Infrastructure.Persistence;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Interfaces;

namespace NamViet.ERP.Tests.Realtime;

public class RealtimeChangeSyncTests
{
    [Fact]
    public void RealtimeChangeBuffer_StagesCommitsDiscardsAndDeduplicatesPreservingOrder()
    {
        var buffer = new RealtimeChangeBuffer();

        // Save 1: stages & commits two changes (plus an identical duplicate)
        buffer.Stage([
            new RealtimeEntityChange("PurchaseOrder", "updated", "PO-0001"),
            new RealtimeEntityChange("WarehouseTransaction", "deleted", "NK-0001", "Import"),
            new RealtimeEntityChange("PurchaseOrder", "updated", "PO-0001"),
        ]);
        buffer.CommitStaged();

        // Save 2: stages a change then fails -> DiscardStaged must NOT wipe Save 1's committed changes
        buffer.Stage([
            new RealtimeEntityChange("PurchasePlan", "updated", "KH-0001"),
        ]);
        buffer.DiscardStaged();

        // Save 3: stages empty (e.g. only ignored entities) then commits
        buffer.Stage([]);
        buffer.CommitStaged();

        // Save 4: stages same item as Save 1 + a new distinct item (different SubType)
        buffer.Stage([
            new RealtimeEntityChange("WarehouseTransaction", "deleted", "NK-0001", "Import"),
            new RealtimeEntityChange("WarehouseTransaction", "created", "XK-0002", "Export"),
        ]);
        buffer.CommitStaged();

        // Leave an uncommitted staged change to verify DrainCommitted clears both committed + staged
        buffer.Stage([
            new RealtimeEntityChange("Material", "updated"),
        ]);

        var drained = buffer.DrainCommitted();

        Assert.Equal(
            [
                new RealtimeEntityChange("PurchaseOrder", "updated", "PO-0001"),
                new RealtimeEntityChange("WarehouseTransaction", "deleted", "NK-0001", "Import"),
                new RealtimeEntityChange("WarehouseTransaction", "created", "XK-0002", "Export"),
            ],
            drained);

        Assert.Empty(buffer.DrainCommitted());

        // Calling CommitStaged after DrainCommitted must have nothing left from the earlier uncommitted stage
        buffer.CommitStaged();
        Assert.Empty(buffer.DrainCommitted());
    }

    [Fact]
    public async Task Interceptor_WithWarehouseDbContext_CapturesPoUpdateAndImportDelete_AndIgnoresActivityEvent()
    {
        var buffer = new RealtimeChangeBuffer();
        var interceptor = new RealtimeChangeCollectorInterceptor(buffer);

        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"rt-wh-{Guid.NewGuid():N}")
            .AddInterceptors(interceptor)
            .Options;

        await using var db = new WarehouseDbContext(options);

        // Seed PO + draft Import transaction
        var po = new PurchaseOrder
        {
            Code = "PO-2026-0001",
            PlanCode = "KH-2026-0001",
            ProjectCode = "DA-01",
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            OrderPlacementStatus = PurchaseOrderPlacementStatuses.Placed,
        };
        var importTx = new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-0054",
            TransactionType = TransactionType.Import,
            ReferenceCode = po.Code,
            ApprovalStatus = ApprovalStatus.Draft,
        };
        db.PurchaseOrders.Add(po);
        db.WarehouseTransactions.Add(importTx);
        await db.SaveChangesAsync();

        // Clear initial seed changes
        var seeded = buffer.DrainCommitted();
        Assert.Contains(seeded, c => c == new RealtimeEntityChange("PurchaseOrder", "created", "PO-2026-0001"));
        Assert.Contains(seeded, c => c == new RealtimeEntityChange("WarehouseTransaction", "created", "NK-0054", "Import"));

        // Simulate PO Cancel: update PO + delete draft NK + append ActivityEvent in same SaveChanges
        po.ApprovalStatus = PurchaseOrderApprovalStatuses.Cancelled;
        po.OrderPlacementStatus = PurchaseOrderPlacementStatuses.NotPlaced;
        db.WarehouseTransactions.Remove(importTx);
        db.ActivityEvents.Add(new ActivityEvent
        {
            Module = ActivityModules.Purchasing,
            Action = ActivityActions.PoCancelled,
            EntityType = nameof(PurchaseOrder),
            EntityCode = po.Code,
            Message = "Hủy PO PO-2026-0001",
            CategoryLabel = ActivityCategories.Order,
        });

        await db.SaveChangesAsync();

        var changes = buffer.DrainCommitted();
        Assert.Equal(2, changes.Count);
        Assert.Contains(new RealtimeEntityChange("PurchaseOrder", "updated", "PO-2026-0001"), changes);
        Assert.Contains(new RealtimeEntityChange("WarehouseTransaction", "deleted", "NK-0054", "Import"), changes);
        Assert.DoesNotContain(changes, c => c.EntityType == nameof(ActivityEvent));
    }

    [Fact]
    public async Task Interceptor_SkipsTemporaryIntIdOnAdd_CapturesIdOnModify_AndExtractsOtherCandidateKeys()
    {
        var buffer = new RealtimeChangeBuffer();
        var interceptor = new RealtimeChangeCollectorInterceptor(buffer);

        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"rt-keys-{Guid.NewGuid():N}")
            .AddInterceptors(interceptor)
            .Options;

        await using var db = new WarehouseDbContext(options);

        // Real InMemory assigns final positive Id (IsTemporary == false) eagerly on Add;
        // SQLite / PostgreSQL assign temporary negative Id (IsTemporary == true) during SavingChanges.
        await using var sqlite = new SqliteConnection("DataSource=:memory:");
        await sqlite.OpenAsync();
        var sqliteOptions = new DbContextOptionsBuilder<TestDataProtectionContext>()
            .UseSqlite(sqlite)
            .AddInterceptors(interceptor)
            .Options;
        await using var sqliteDb = new TestDataProtectionContext(sqliteOptions);
        await sqliteDb.Database.EnsureCreatedAsync();

        var tracked = new TestTrackedEntity { Code = string.Empty, Name = "Vật tư test" };
        sqliteDb.TrackedEntities.Add(tracked);
        await sqliteDb.SaveChangesAsync();

        var addedTracked = buffer.DrainCommitted();
        var addedItem = Assert.Single(addedTracked);
        Assert.Equal(new RealtimeEntityChange("TestTrackedEntity", "created", null), addedItem);

        // On modify, persisted positive Id is non-temporary and must be emitted
        tracked.Name = "Vật tư test (Updated)";
        await sqliteDb.SaveChangesAsync();
        var modifiedTracked = buffer.DrainCommitted();
        Assert.Equal(
            [new RealtimeEntityChange("TestTrackedEntity", "updated", tracked.Id.ToString())],
            modifiedTracked);

        // Candidate key priority on WarehouseDbContext: LoanCode (over MaterialCode), ProjectCode, VoucherCode (over Id), PlanCode (over Id), MaterialCode, SupplierCode
        var project = new Project
        {
            ProjectCode = "DA-NV-01",
            ProjectName = "Dự án Nhà máy Nam Việt",
        };
        var lendingProject = new Project
        {
            ProjectCode = "DA-NV-02",
            ProjectName = "Dự án Kho Trung Tâm",
        };
        var stocktake = new Stocktake
        {
            Id = "st-001",
            VoucherCode = "KK-0001",
            WarehouseId = "wh-general",
        };
        var planLine = new PurchasePlanLine
        {
            PlanCode = "KH-2026-0099",
            LineNo = 1,
            ProductName = "Ống thép D50",
        };
        var material = new Material
        {
            MaterialCode = "VT-THEP-01",
            MaterialName = "Thép hộp 40x40x2mm",
            Unit = "cây",
            IsActive = true,
        };
        var supplier = new Supplier
        {
            SupplierCode = "NCC-NAMVIET-01",
            SupplierName = "Công ty TNHH Thiết Bị Nam Việt",
        };
        var loan = new ProjectMaterialLoan
        {
            LoanCode = "MT-20261217-0001",
            BorrowingProjectCode = "DA-NV-01",
            LendingProjectCode = "DA-NV-02",
            MaterialCode = "VT-THEP-01",
            LoanQty = 10m,
        };

        db.Projects.AddRange(project, lendingProject);
        db.Stocktakes.Add(stocktake);
        db.PurchasePlanLines.Add(planLine);
        db.Materials.Add(material);
        db.Suppliers.Add(supplier);
        db.ProjectMaterialLoans.Add(loan);
        await db.SaveChangesAsync();

        var added = buffer.DrainCommitted();
        Assert.Contains(new RealtimeEntityChange("Project", "created", "DA-NV-01"), added);
        Assert.Contains(new RealtimeEntityChange("Stocktake", "created", "KK-0001"), added);
        Assert.Contains(new RealtimeEntityChange("PurchasePlanLine", "created", "KH-2026-0099"), added);
        Assert.Contains(new RealtimeEntityChange("Material", "created", "VT-THEP-01"), added);
        Assert.Contains(new RealtimeEntityChange("Supplier", "created", "NCC-NAMVIET-01"), added);
        Assert.Contains(new RealtimeEntityChange("ProjectMaterialLoan", "created", loan.LoanCode), added);
    }

    [Fact]
    public async Task Interceptor_IgnoresNoisyIdentityAndDataProtectionEntities_AndDiscardsOnFailure()
    {
        var buffer = new RealtimeChangeBuffer();
        var interceptor = new RealtimeChangeCollectorInterceptor(buffer);

        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseInMemoryDatabase($"rt-id-{Guid.NewGuid():N}")
            .AddInterceptors(interceptor)
            .Options;

        await using var db = new IdentityDbContext(options);

        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "ketoan@namviet.vn",
            Email = "ketoan@namviet.vn",
            EmployeeCode = "NV-010",
            Name = "Nguyễn Thị Kế Toán",
        };
        db.Users.Add(user);
        db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            Token = "rt-secret",
            TokenHash = "hash-secret",
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        });
        db.SystemErrorLogs.Add(new SystemErrorLog
        {
            TraceId = "ERR-1217-ABCD",
            ErrorCode = "ERR_TEST",
            StatusCode = 500,
            Title = "Lỗi test",
            UserMessage = "Lỗi test",
            TechnicalDetail = "Detail",
            HttpMethod = "GET",
            RequestPath = "/api/test",
        });
        db.UserTokens.Add(new IdentityUserToken<Guid>
        {
            UserId = user.Id,
            LoginProvider = "Default",
            Name = "Refresh",
            Value = "val",
        });
        db.UserLogins.Add(new IdentityUserLogin<Guid>
        {
            UserId = user.Id,
            LoginProvider = "Google",
            ProviderKey = "g-123",
        });
        db.UserClaims.Add(new IdentityUserClaim<Guid>
        {
            UserId = user.Id,
            ClaimType = "perm",
            ClaimValue = "wms.imports.view:all",
        });

        await db.SaveChangesAsync();

        var changes = buffer.DrainCommitted();
        var single = Assert.Single(changes);
        Assert.Equal(new RealtimeEntityChange("ApplicationUser", "created", user.Id.ToString()), single);

        // Also check DataProtectionKey is ignored
        var dpOptions = new DbContextOptionsBuilder<TestDataProtectionContext>()
            .UseInMemoryDatabase($"rt-dp-{Guid.NewGuid():N}")
            .AddInterceptors(interceptor)
            .Options;

        await using var dpDb = new TestDataProtectionContext(dpOptions);
        dpDb.DataProtectionKeys.Add(new DataProtectionKey { Id = 1, FriendlyName = "key-1" });
        await dpDb.SaveChangesAsync();
        Assert.Empty(buffer.DrainCommitted());

        // Real DB failure via SQLite unique constraint must trigger SaveChangesFailed* and discard staged changes
        await using var sqlite = new SqliteConnection("DataSource=:memory:");
        await sqlite.OpenAsync();
        var failOptions = new DbContextOptionsBuilder<TestDataProtectionContext>()
            .UseSqlite(sqlite)
            .AddInterceptors(interceptor)
            .Options;

        await using var failDb = new TestDataProtectionContext(failOptions);
        await failDb.Database.EnsureCreatedAsync();

        failDb.TrackedEntities.Add(new TestTrackedEntity { Code = "DUP-01" });
        await failDb.SaveChangesAsync();
        Assert.Single(buffer.DrainCommitted());

        failDb.TrackedEntities.Add(new TestTrackedEntity { Code = "DUP-01" });
        await Assert.ThrowsAsync<DbUpdateException>(() => failDb.SaveChangesAsync());
        Assert.Empty(buffer.DrainCommitted());

        failDb.ChangeTracker.Clear();
        failDb.TrackedEntities.Add(new TestTrackedEntity { Code = "DUP-01" });
        Assert.Throws<DbUpdateException>(() => failDb.SaveChanges());
        Assert.Empty(buffer.DrainCommitted());
    }

    [Fact]
    public async Task BroadcastMiddleware_BroadcastsOn2xx_SkipsOn4xx5xx_AndSwallowsSignalRExceptions()
    {
        var userId = Guid.NewGuid();
        var authUser = new FakeCurrentUser(isAuthenticated: true, id: userId, name: "Trần Văn Kho");
        var anonUser = new FakeCurrentUser(isAuthenticated: false, id: Guid.Empty, name: string.Empty);

        // 1. HTTP 200 with committed changes -> broadcasts "data.changed"
        var buffer = new RealtimeChangeBuffer();
        var hub = new FakeActivityHubContext();
        var middleware = new RealtimeBroadcastMiddleware(
            async ctx =>
            {
                buffer.Stage([
                    new RealtimeEntityChange("PurchaseOrder", "updated", "PO-001"),
                    new RealtimeEntityChange("PurchaseOrder", "updated", "PO-001"),
                    new RealtimeEntityChange("WarehouseTransaction", "deleted", "NK-001", "Import"),
                ]);
                buffer.CommitStaged();
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                await Task.CompletedTask;
            },
            NullLogger<RealtimeBroadcastMiddleware>.Instance);

        var okCtx = new DefaultHttpContext();
        okCtx.Request.Method = HttpMethods.Post;
        okCtx.Request.Path = "/api/wms/imports";
        await middleware.InvokeAsync(okCtx, buffer, authUser, hub);

        Assert.Equal(StatusCodes.Status200OK, okCtx.Response.StatusCode);
        var sent = Assert.Single(hub.ClientProxy.SentMessages);
        Assert.Equal(ActivityHub.DataChanged, sent.Method);
        var arg = Assert.Single(sent.Args);
        var payload = Assert.IsType<DataChangedBatchDto>(arg);
        Assert.Equal(userId, payload.ActorUserId);
        Assert.Equal("Trần Văn Kho", payload.ActorName);
        Assert.Equal(
            [
                new RealtimeEntityChange("PurchaseOrder", "updated", "PO-001"),
                new RealtimeEntityChange("WarehouseTransaction", "deleted", "NK-001", "Import"),
            ],
            payload.Changes);
        Assert.Empty(buffer.DrainCommitted());

        // 2. HTTP 400 and HTTP 500 -> does NOT broadcast, drains committed changes
        foreach (var statusCode in new[] { StatusCodes.Status400BadRequest, StatusCodes.Status500InternalServerError })
        {
            var errHub = new FakeActivityHubContext();
            var errMiddleware = new RealtimeBroadcastMiddleware(
                ctx =>
                {
                    buffer.Stage([new RealtimeEntityChange("PurchasePlan", "updated", "KH-001")]);
                    buffer.CommitStaged();
                    ctx.Response.StatusCode = statusCode;
                    return Task.CompletedTask;
                },
                NullLogger<RealtimeBroadcastMiddleware>.Instance);

            var errCtx = new DefaultHttpContext();
            errCtx.Request.Method = HttpMethods.Post;
            await errMiddleware.InvokeAsync(errCtx, buffer, authUser, errHub);

            Assert.Empty(errHub.ClientProxy.SentMessages);
            Assert.Empty(buffer.DrainCommitted());
        }

        // 3. SignalR throws exception on HTTP 200 -> swallowed, HTTP 200 succeeds; also verify anonymous actor fallback
        var throwingHub = new FakeActivityHubContext(throwOnSend: new InvalidOperationException("SignalR down"));
        var throwingMiddleware = new RealtimeBroadcastMiddleware(
            ctx =>
            {
                buffer.Stage([new RealtimeEntityChange("Project", "created", "DA-99")]);
                buffer.CommitStaged();
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            NullLogger<RealtimeBroadcastMiddleware>.Instance);

        var resilientCtx = new DefaultHttpContext();
        resilientCtx.Request.Method = HttpMethods.Post;
        await throwingMiddleware.InvokeAsync(resilientCtx, buffer, anonUser, throwingHub);

        Assert.Equal(StatusCodes.Status200OK, resilientCtx.Response.StatusCode);
        Assert.Equal(1, throwingHub.ClientProxy.AttemptCount);
        var failedPayload = Assert.IsType<DataChangedBatchDto>(Assert.Single(throwingHub.ClientProxy.LastAttemptArgs!));
        Assert.Null(failedPayload.ActorUserId);
        Assert.Equal("Hệ thống", failedPayload.ActorName);

        // 4. Unhandled exception in next() -> does NOT broadcast even though Response.StatusCode defaults to 200
        var exHub = new FakeActivityHubContext();
        var exMiddleware = new RealtimeBroadcastMiddleware(
            _ =>
            {
                buffer.Stage([new RealtimeEntityChange("PurchaseOrder", "updated", "PO-ERR")]);
                buffer.CommitStaged();
                throw new InvalidOperationException("Downstream failure");
            },
            NullLogger<RealtimeBroadcastMiddleware>.Instance);

        var exCtx = new DefaultHttpContext();
        exCtx.Request.Method = HttpMethods.Post;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => exMiddleware.InvokeAsync(exCtx, buffer, authUser, exHub));
        Assert.Empty(exHub.ClientProxy.SentMessages);
        buffer.DrainCommitted();

        // 5. Empty buffer on HTTP 200 -> does NOT broadcast
        var emptyHub = new FakeActivityHubContext();
        var emptyMiddleware = new RealtimeBroadcastMiddleware(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            NullLogger<RealtimeBroadcastMiddleware>.Instance);
        var emptyCtx = new DefaultHttpContext();
        emptyCtx.Request.Method = HttpMethods.Post;
        await emptyMiddleware.InvokeAsync(emptyCtx, buffer, authUser, emptyHub);
        Assert.Empty(emptyHub.ClientProxy.SentMessages);

        // 6. Read-only HTTP methods (GET, HEAD, OPTIONS, TRACE) and auth login/refresh/logout endpoints ->
        // must NOT broadcast even on HTTP 200 with committed changes, and must still drain the buffer
        var skippedCases = new (string Method, string Path)[]
        {
            (HttpMethods.Get, "/api/imports"),
            (HttpMethods.Head, "/api/exports"),
            (HttpMethods.Options, "/api/imports"),
            (HttpMethods.Trace, "/api/imports"),
            (HttpMethods.Post, "/api/auth/login"),
            (HttpMethods.Post, "/api/auth/refresh"),
            (HttpMethods.Post, "/api/auth/logout"),
        };

        foreach (var (method, path) in skippedCases)
        {
            var skippedHub = new FakeActivityHubContext();
            var skippedMiddleware = new RealtimeBroadcastMiddleware(
                ctx =>
                {
                    buffer.Stage([new RealtimeEntityChange("ApplicationUser", "updated", userId.ToString())]);
                    buffer.CommitStaged();
                    ctx.Response.StatusCode = StatusCodes.Status200OK;
                    return Task.CompletedTask;
                },
                NullLogger<RealtimeBroadcastMiddleware>.Instance);

            var skippedCtx = new DefaultHttpContext();
            skippedCtx.Request.Method = method;
            skippedCtx.Request.Path = path;
            await skippedMiddleware.InvokeAsync(skippedCtx, buffer, authUser, skippedHub);

            Assert.Equal(StatusCodes.Status200OK, skippedCtx.Response.StatusCode);
            Assert.Empty(skippedHub.ClientProxy.SentMessages);
            Assert.Empty(buffer.DrainCommitted());
        }
    }

    [Fact]
    public void AllThreeDbContexts_AttachRegisteredIInterceptorFromDi()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = "Host=localhost;Port=5432;Database=mayzer_test;Username=postgres;Password=secret",
                ["Jwt:SigningKey"] = "unit-test-signing-key-at-least-32-chars-long!",
                ["Jwt:Issuer"] = "MayzerTest",
                ["Jwt:Audience"] = "MayzerTest",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddWarehouseModule(config);
        services.AddHrModule(config);
        services.AddIdentityModule(config);
        services.AddScoped<IRealtimeChangeBuffer, RealtimeChangeBuffer>();
        services.AddScoped<RealtimeChangeCollectorInterceptor>();
        services.AddScoped<IInterceptor>(sp => sp.GetRequiredService<RealtimeChangeCollectorInterceptor>());

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });
        using var scope = provider.CreateScope();

        AssertInterceptorAttached<WarehouseDbContext>(scope.ServiceProvider);
        AssertInterceptorAttached<HrDbContext>(scope.ServiceProvider);
        AssertInterceptorAttached<IdentityDbContext>(scope.ServiceProvider);
    }

    private static void AssertInterceptorAttached<TContext>(IServiceProvider sp) where TContext : DbContext
    {
        var options = sp.GetRequiredService<DbContextOptions<TContext>>();
        var coreExt = options.FindExtension<CoreOptionsExtension>();
        Assert.NotNull(coreExt);
        Assert.Contains(coreExt!.Interceptors, i => i is RealtimeChangeCollectorInterceptor);
    }

    private sealed class DataProtectionKey
    {
        public int Id { get; set; }
        public string? FriendlyName { get; set; }
    }

    private sealed class TestTrackedEntity
    {
        public int Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    private sealed class TestDataProtectionContext(DbContextOptions<TestDataProtectionContext> options)
        : DbContext(options)
    {
        public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
        public DbSet<TestTrackedEntity> TrackedEntities => Set<TestTrackedEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<TestTrackedEntity>().HasIndex(e => e.Code).IsUnique();
        }
    }

    private sealed class FakeCurrentUser(bool isAuthenticated, Guid id, string name) : ICurrentUser
    {
        public Guid Id => id;
        public string Email => string.Empty;
        public string Name => name;
        public string EmployeeCode => string.Empty;
        public int? EmployeeId => null;
        public IReadOnlyList<string> Roles => [];
        public IReadOnlyList<string> Permissions => [];
        public bool IsAuthenticated => isAuthenticated;
        public bool IsInRole(string role) => false;
        public bool HasPermission(string permission) => false;
    }

    private sealed class FakeActivityHubContext(Exception? throwOnSend = null) : IHubContext<ActivityHub>
    {
        public FakeClientProxy ClientProxy { get; } = new(throwOnSend);
        public IHubClients Clients => new FakeHubClients(ClientProxy);
        public IGroupManager Groups => throw new NotImplementedException();
    }

    private sealed class FakeHubClients(IClientProxy all) : IHubClients
    {
        public IClientProxy All => all;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => all;
        public IClientProxy Client(string connectionId) => all;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => all;
        public IClientProxy Group(string groupName) => all;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => all;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => all;
        public IClientProxy User(string userId) => all;
        public IClientProxy Users(IReadOnlyList<string> userIds) => all;
    }

    private sealed class FakeClientProxy(Exception? throwOnSend) : IClientProxy
    {
        public int AttemptCount { get; private set; }
        public object?[]? LastAttemptArgs { get; private set; }
        public List<(string Method, object?[] Args)> SentMessages { get; } = [];

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            AttemptCount++;
            LastAttemptArgs = args;
            if (throwOnSend is not null)
                throw throwOnSend;

            SentMessages.Add((method, args));
            return Task.CompletedTask;
        }
    }
}
