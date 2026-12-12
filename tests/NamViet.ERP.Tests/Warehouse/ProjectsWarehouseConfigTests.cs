using System.Security.Claims;
using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;

namespace NamViet.ERP.Tests.Warehouse;

public class ProjectsWarehouseConfigTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly ProjectsController _controller;

    public ProjectsWarehouseConfigTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new WarehouseDbContext(options);

        _controller = new ProjectsController(
            _db,
            null!,
            new ProjectBudgetService(_db),
            new InlineValidator<CreateProjectRequest>(),
            new InlineValidator<UpdateProjectRequest>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(PermissionCatalog.ClaimType, PriceVisibility.Permission)],
                        "Test"))
                }
            }
        };
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }

    private async Task<(Project Project, Guid PmId, Guid InitialKeeperId)> SeedProjectAsync(
        string code = "DA-2026-002",
        bool withWarehouse = true,
        bool warehouseSoftDeleted = false)
    {
        var pmId = Guid.NewGuid();
        var keeperId = Guid.NewGuid();
        var project = new Project
        {
            ProjectCode = code,
            ProjectName = "Nhà máy Điện mặt trời Long An",
            ProjectType = ProjectType.Project,
            PmId = pmId,
            PmName = "Nguyễn Văn Khoa",
            ClientName = "Công ty Cổ phần Năng lượng Mekong",
            ScMembers = "Trần Thị Mai An, Lê Hoàng Long",
            StartDate = new DateOnly(2026, 3, 15),
            EndDate = new DateOnly(2026, 12, 31),
            MaterialBudget = 500_000_000m,
            Status = ProjectStatus.Active,
            Stage = "Thi công",
            UpdatedAt = new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc),
        };
        _db.Projects.Add(project);
        _db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
        {
            ProjectCode = code,
            UserId = keeperId,
            DisplayName = "Phạm Quốc Bảo",
        });

        if (withWarehouse)
        {
            _db.WmsWarehouses.Add(new WmsWarehouse
            {
                Id = code,
                Code = code,
                Name = project.ProjectName,
                Group = "Kho dự án",
                Status = warehouseSoftDeleted ? "inactive" : "active",
                DeletedAt = warehouseSoftDeleted ? DateTime.UtcNow.AddDays(-1) : null,
            });
        }

        await _db.SaveChangesAsync();
        return (project, pmId, keeperId);
    }

    private static Dictionary<string, string[]> ExtractErrors(BadRequestObjectResult badRequest)
    {
        var json = JsonSerializer.Serialize(badRequest.Value);
        using var doc = JsonDocument.Parse(json);
        var errorsEl = doc.RootElement.GetProperty("errors");
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var prop in errorsEl.EnumerateObject())
        {
            result[prop.Name] = prop.Value.EnumerateArray()
                .Select(item => item.GetString() ?? string.Empty)
                .ToArray();
        }
        return result;
    }

    [Fact]
    public async Task UpdateWarehouseConfig_updates_keepers_and_budget_while_preserving_master_fields()
    {
        var (_, pmId, initialKeeperId) = await SeedProjectAsync();
        var newKeeper1 = Guid.NewGuid();
        var newKeeper2 = Guid.NewGuid();

        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers:
            [
                new ProjectWarehouseKeeperDto(newKeeper1, "Hoàng Minh Tuấn"),
                new ProjectWarehouseKeeperDto(newKeeper2, "Đỗ Thanh Hà"),
            ],
            MaterialBudget: 750_000_000m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var dto = Assert.IsType<ProjectDto>(ok.Value);

        Assert.Equal("DA-2026-002", dto.ProjectCode);
        Assert.Equal(750_000_000m, dto.MaterialBudget);
        Assert.Equal(750_000_000m, dto.MaterialBudgetRemaining);
        Assert.NotNull(dto.WarehouseKeepers);
        Assert.Equal(2, dto.WarehouseKeepers.Count);
        Assert.DoesNotContain(dto.WarehouseKeepers, k => k.UserId == initialKeeperId);
        Assert.Contains(dto.WarehouseKeepers, k => k.UserId == newKeeper1 && k.DisplayName == "Hoàng Minh Tuấn");
        Assert.Contains(dto.WarehouseKeepers, k => k.UserId == newKeeper2 && k.DisplayName == "Đỗ Thanh Hà");

        // Master EPC fields must NEVER be altered
        Assert.Equal("Nhà máy Điện mặt trời Long An", dto.ProjectName);
        Assert.Equal(pmId, dto.PmId);
        Assert.Equal("Nguyễn Văn Khoa", dto.PmName);
        Assert.Equal("Công ty Cổ phần Năng lượng Mekong", dto.ClientName);
        Assert.Equal("Trần Thị Mai An, Lê Hoàng Long", dto.ScMembers);
        Assert.Equal(new DateOnly(2026, 3, 15), dto.StartDate);
        Assert.Equal(new DateOnly(2026, 12, 31), dto.EndDate);
        Assert.Equal(nameof(ProjectStatus.Active), dto.Status);
        Assert.Equal("Thi công", dto.Stage);

        // Verify persisted DB state
        var persisted = await _db.Projects.AsNoTracking().FirstAsync(p => p.ProjectCode == "DA-2026-002");
        Assert.Equal(750_000_000m, persisted.MaterialBudget);
        Assert.True(persisted.UpdatedAt > new DateTime(2026, 3, 15, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal("Nhà máy Điện mặt trời Long An", persisted.ProjectName);
        Assert.Equal(pmId, persisted.PmId);
        Assert.Equal("Nguyễn Văn Khoa", persisted.PmName);
        Assert.Equal("Công ty Cổ phần Năng lượng Mekong", persisted.ClientName);
        Assert.Equal("Trần Thị Mai An, Lê Hoàng Long", persisted.ScMembers);
        Assert.Equal(new DateOnly(2026, 3, 15), persisted.StartDate);
        Assert.Equal(new DateOnly(2026, 12, 31), persisted.EndDate);
        Assert.Equal(ProjectStatus.Active, persisted.Status);
        Assert.Equal("Thi công", persisted.Stage);

        var persistedKeepers = await _db.ProjectWarehouseKeepers
            .AsNoTracking()
            .Where(k => k.ProjectCode == "DA-2026-002")
            .ToListAsync();
        Assert.Equal(2, persistedKeepers.Count);
        Assert.Contains(persistedKeepers, k => k.UserId == newKeeper1 && k.DisplayName == "Hoàng Minh Tuấn");
        Assert.Contains(persistedKeepers, k => k.UserId == newKeeper2 && k.DisplayName == "Đỗ Thanh Hà");
    }

    [Fact]
    public async Task UpdateWarehouseConfig_updates_only_budget_when_keepers_is_null()
    {
        var (_, _, initialKeeperId) = await SeedProjectAsync();

        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: null,
            MaterialBudget: 880_000_000m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var dto = Assert.IsType<ProjectDto>(ok.Value);
        Assert.Equal(880_000_000m, dto.MaterialBudget);
        Assert.NotNull(dto.WarehouseKeepers);
        var keeper = Assert.Single(dto.WarehouseKeepers);
        Assert.Equal(initialKeeperId, keeper.UserId);
        Assert.Equal("Phạm Quốc Bảo", keeper.DisplayName);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_updates_only_keepers_when_budget_is_null()
    {
        await SeedProjectAsync();
        var newKeeperId = Guid.NewGuid();

        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(newKeeperId, "Vũ Hải Nam")],
            MaterialBudget: null);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var dto = Assert.IsType<ProjectDto>(ok.Value);
        Assert.Equal(500_000_000m, dto.MaterialBudget);
        Assert.NotNull(dto.WarehouseKeepers);
        var keeper = Assert.Single(dto.WarehouseKeepers);
        Assert.Equal(newKeeperId, keeper.UserId);
        Assert.Equal("Vũ Hải Nam", keeper.DisplayName);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_normalizes_and_deduplicates_keepers()
    {
        await SeedProjectAsync();
        var keeperId = Guid.NewGuid();

        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers:
            [
                new ProjectWarehouseKeeperDto(Guid.Empty, "Tài khoản không hợp lệ"),
                new ProjectWarehouseKeeperDto(keeperId, "  Nguyễn Thành Công  "),
                new ProjectWarehouseKeeperDto(keeperId, "Tên trùng bị bỏ"),
            ],
            MaterialBudget: 620_000_000m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var dto = Assert.IsType<ProjectDto>(ok.Value);
        Assert.NotNull(dto.WarehouseKeepers);
        var keeper = Assert.Single(dto.WarehouseKeepers);
        Assert.Equal(keeperId, keeper.UserId);
        Assert.Equal("Nguyễn Thành Công", keeper.DisplayName);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_ensures_mirror_warehouse_when_missing()
    {
        await SeedProjectAsync(code: "DA-2026-NOWH", withWarehouse: false);
        var keeperId = Guid.NewGuid();

        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(keeperId, "Lê Thị Hương")],
            MaterialBudget: 400_000_000m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-NOWH", request, CancellationToken.None);

        Assert.IsType<OkObjectResult>(actionResult.Result);
        var warehouse = await _db.WmsWarehouses.AsNoTracking().FirstOrDefaultAsync(w => w.Id == "DA-2026-NOWH");
        Assert.NotNull(warehouse);
        Assert.Null(warehouse.DeletedAt);
        Assert.Equal("Nhà máy Điện mặt trời Long An", warehouse.Name);
        Assert.Equal("Kho dự án", warehouse.Group);
        Assert.Equal("active", warehouse.Status);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_restores_soft_deleted_mirror_warehouse()
    {
        await SeedProjectAsync(code: "DA-2026-DELWH", withWarehouse: true, warehouseSoftDeleted: true);
        var keeperId = Guid.NewGuid();

        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(keeperId, "Lê Thị Hương")],
            MaterialBudget: 400_000_000m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-DELWH", request, CancellationToken.None);

        Assert.IsType<OkObjectResult>(actionResult.Result);
        var warehouse = await _db.WmsWarehouses.AsNoTracking().FirstOrDefaultAsync(w => w.Id == "DA-2026-DELWH");
        Assert.NotNull(warehouse);
        Assert.Null(warehouse.DeletedAt);
        Assert.Equal("active", warehouse.Status);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_returns_NotFound_when_project_does_not_exist()
    {
        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(Guid.NewGuid(), "Thủ kho A")],
            MaterialBudget: 100_000_000m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-MISSING", request, CancellationToken.None);

        Assert.IsType<NotFoundResult>(actionResult.Result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-50000)]
    public async Task UpdateWarehouseConfig_returns_BadRequest_when_material_budget_is_not_positive(decimal invalidBudget)
    {
        var (_, _, initialKeeperId) = await SeedProjectAsync();
        var newKeeperId = Guid.NewGuid();

        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(newKeeperId, "Thủ kho mới")],
            MaterialBudget: invalidBudget);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(actionResult.Result);
        var errors = ExtractErrors(badRequest);
        Assert.True(errors.ContainsKey("materialBudget"));
        Assert.Contains("Vui lòng nhập ngân sách vật tư", errors["materialBudget"]);

        // Ensure DB state remained unchanged
        var project = await _db.Projects.AsNoTracking().FirstAsync(p => p.ProjectCode == "DA-2026-002");
        Assert.Equal(500_000_000m, project.MaterialBudget);
        var keepers = await _db.ProjectWarehouseKeepers.AsNoTracking().Where(k => k.ProjectCode == "DA-2026-002").ToListAsync();
        var keeper = Assert.Single(keepers);
        Assert.Equal(initialKeeperId, keeper.UserId);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_returns_BadRequest_when_material_budget_exceeds_max_limit()
    {
        await SeedProjectAsync();
        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(Guid.NewGuid(), "Thủ kho mới")],
            MaterialBudget: 10_000_000_000_000_000m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(actionResult.Result);
        var errors = ExtractErrors(badRequest);
        Assert.True(errors.ContainsKey("materialBudget"));
        Assert.Contains(
            "Ngân sách vật tư vượt quá giới hạn cho phép (tối đa 9.999.999.999.999.999 đ).",
            errors["materialBudget"]);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_allows_exact_max_material_budget()
    {
        await SeedProjectAsync();
        var keeperId = Guid.NewGuid();
        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(keeperId, "Thủ kho chính")],
            MaterialBudget: 9_999_999_999_999_999m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var dto = Assert.IsType<ProjectDto>(ok.Value);
        Assert.Equal(9_999_999_999_999_999m, dto.MaterialBudget);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_returns_BadRequest_when_warehouse_keepers_list_is_empty()
    {
        var (_, _, initialKeeperId) = await SeedProjectAsync();
        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [],
            MaterialBudget: 650_000_000m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(actionResult.Result);
        var errors = ExtractErrors(badRequest);
        Assert.True(errors.ContainsKey("warehouseKeepers"));
        Assert.Contains("Chọn ít nhất 1 thủ kho phụ trách", errors["warehouseKeepers"]);

        // Ensure DB state remained unchanged
        var project = await _db.Projects.AsNoTracking().FirstAsync(p => p.ProjectCode == "DA-2026-002");
        Assert.Equal(500_000_000m, project.MaterialBudget);
        var keepers = await _db.ProjectWarehouseKeepers.AsNoTracking().Where(k => k.ProjectCode == "DA-2026-002").ToListAsync();
        var keeper = Assert.Single(keepers);
        Assert.Equal(initialKeeperId, keeper.UserId);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_returns_BadRequest_when_warehouse_keepers_normalize_to_empty()
    {
        await SeedProjectAsync();
        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(Guid.Empty, "Không hợp lệ")],
            MaterialBudget: 650_000_000m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(actionResult.Result);
        var errors = ExtractErrors(badRequest);
        Assert.True(errors.ContainsKey("warehouseKeepers"));
        Assert.Contains("Chọn ít nhất 1 thủ kho phụ trách", errors["warehouseKeepers"]);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_returns_both_errors_when_budget_and_keepers_both_invalid()
    {
        await SeedProjectAsync();
        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [],
            MaterialBudget: 0m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var badRequest = Assert.IsType<BadRequestObjectResult>(actionResult.Result);
        var errors = ExtractErrors(badRequest);
        Assert.True(errors.ContainsKey("materialBudget"));
        Assert.True(errors.ContainsKey("warehouseKeepers"));
        Assert.Contains("Vui lòng nhập ngân sách vật tư", errors["materialBudget"]);
        Assert.Contains("Chọn ít nhất 1 thủ kho phụ trách", errors["warehouseKeepers"]);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_can_retain_existing_keeper_and_add_new_keeper()
    {
        var (_, _, initialKeeperId) = await SeedProjectAsync();
        var addedKeeperId = Guid.NewGuid();

        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers:
            [
                new ProjectWarehouseKeeperDto(initialKeeperId, "Phạm Quốc Bảo (Cập nhật)"),
                new ProjectWarehouseKeeperDto(addedKeeperId, "Ngô Quang Huy"),
            ],
            MaterialBudget: 500_000_000m);

        var actionResult = await _controller.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var dto = Assert.IsType<ProjectDto>(ok.Value);
        Assert.NotNull(dto.WarehouseKeepers);
        Assert.Equal(2, dto.WarehouseKeepers.Count);
        Assert.Contains(dto.WarehouseKeepers, k => k.UserId == initialKeeperId && k.DisplayName == "Phạm Quốc Bảo (Cập nhật)");
        Assert.Contains(dto.WarehouseKeepers, k => k.UserId == addedKeeperId && k.DisplayName == "Ngô Quang Huy");
    }

    [Fact]
    public async Task UpdateWarehouseConfig_returns_Forbid_when_material_budget_is_set_without_price_visibility()
    {
        await SeedProjectAsync();
        var controllerWithoutPrice = new ProjectsController(
            _db,
            null!,
            new ProjectBudgetService(_db),
            new InlineValidator<CreateProjectRequest>(),
            new InlineValidator<UpdateProjectRequest>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(PermissionCatalog.ClaimType, "wms.warehouse_projects.update")],
                        "Test"))
                }
            }
        };

        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: null,
            MaterialBudget: 999_000_000m);

        var actionResult = await controllerWithoutPrice.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        Assert.IsType<ForbidResult>(actionResult.Result);
        var project = await _db.Projects.FirstAsync(p => p.ProjectCode == "DA-2026-002");
        Assert.Equal(500_000_000m, project.MaterialBudget);
    }

    [Fact]
    public async Task UpdateWarehouseConfig_allows_updating_keepers_without_price_visibility_when_budget_is_null()
    {
        await SeedProjectAsync();
        var newKeeperId = Guid.NewGuid();
        var controllerWithoutPrice = new ProjectsController(
            _db,
            null!,
            new ProjectBudgetService(_db),
            new InlineValidator<CreateProjectRequest>(),
            new InlineValidator<UpdateProjectRequest>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(PermissionCatalog.ClaimType, "wms.warehouse_projects.update")],
                        "Test"))
                }
            }
        };

        var request = new UpdateProjectWarehouseConfigRequest(
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(newKeeperId, "Trần Văn Minh")],
            MaterialBudget: null);

        var actionResult = await controllerWithoutPrice.UpdateWarehouseConfig("DA-2026-002", request, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var dto = Assert.IsType<ProjectDto>(ok.Value);
        Assert.NotNull(dto.WarehouseKeepers);
        var keeper = Assert.Single(dto.WarehouseKeepers);
        Assert.Equal(newKeeperId, keeper.UserId);
        Assert.Equal("Trần Văn Minh", keeper.DisplayName);
    }
}
