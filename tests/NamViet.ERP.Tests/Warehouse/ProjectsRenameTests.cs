using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Application.Validators;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

namespace NamViet.ERP.Tests.Warehouse;

public class ProjectsRenameTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly ProjectsController _controller;

    public ProjectsRenameTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"projrename-{Guid.NewGuid():N}")
            .Options;
        _db = new WarehouseDbContext(options);

        _controller = new ProjectsController(
            _db,
            null!,
            new ProjectBudgetService(_db),
            new CreateProjectValidator(),
            new InlineValidator<UpdateProjectRequest>());
    }

    [Fact]
    public async Task Update_WithNewProjectCode_WhenUnused_RenamesProjectWarehouseAndKeepers()
    {
        var keeperId = Guid.NewGuid();
        var pmId = Guid.NewGuid();
        await _controller.Create(new CreateProjectRequest(
            ProjectCode: "DA-2026-010",
            ProjectName: "Dự án A",
            ProjectType: ProjectType.Project,
            PmId: pmId,
            PmName: "Nguyễn Văn A",
            StartDate: new DateOnly(2026, 10, 1),
            EndDate: null,
            MaterialBudget: 100_000_000m,
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(keeperId, "Thủ kho A")]), CancellationToken.None);

        var result = await _controller.Update("DA-2026-010", new UpdateProjectRequest(
            ProjectName: "Dự án A - Đổi mã",
            PmId: pmId,
            PmName: "Nguyễn Văn A",
            EndDate: null,
            MaterialBudget: 150_000_000m,
            Status: ProjectStatus.Active,
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(keeperId, "Thủ kho A")],
            NewProjectCode: "DA-2026-099"), CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.Null(await _db.Projects.FirstOrDefaultAsync(p => p.ProjectCode == "DA-2026-010"));
        var renamed = await _db.Projects.FirstOrDefaultAsync(p => p.ProjectCode == "DA-2026-099");
        Assert.NotNull(renamed);
        Assert.Equal("Dự án A - Đổi mã", renamed.ProjectName);

        Assert.Null(await _db.WmsWarehouses.FirstOrDefaultAsync(w => w.Id == "DA-2026-010"));
        var wh = await _db.WmsWarehouses.FirstOrDefaultAsync(w => w.Id == "DA-2026-099");
        Assert.NotNull(wh);
        Assert.Equal("DA-2026-099", wh.Code);
        Assert.Equal("Dự án A - Đổi mã", wh.Name);

        var keepers = await _db.ProjectWarehouseKeepers.Where(k => k.ProjectCode == "DA-2026-099").ToListAsync();
        Assert.Single(keepers);
    }

    [Fact]
    public async Task Update_WithNewProjectCode_WhenDuplicate_ReturnsConflict()
    {
        var pmId = Guid.NewGuid();
        await _controller.Create(new CreateProjectRequest(
            "DA-2026-011", "Dự án 11", ProjectType.Project, pmId, "PM", new DateOnly(2026, 10, 1), null, 10m), CancellationToken.None);
        await _controller.Create(new CreateProjectRequest(
            "DA-2026-012", "Dự án 12", ProjectType.Project, pmId, "PM", new DateOnly(2026, 10, 1), null, 10m), CancellationToken.None);

        var result = await _controller.Update("DA-2026-011", new UpdateProjectRequest(
            "Dự án 11", pmId, "PM", null, 10m, ProjectStatus.Active, NewProjectCode: "DA-2026-012"), CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public async Task Update_WithNewProjectCode_WhenInUseByPurchasePlan_ReturnsConflict()
    {
        var pmId = Guid.NewGuid();
        await _controller.Create(new CreateProjectRequest(
            "DA-2026-013", "Dự án 13", ProjectType.Project, pmId, "PM", new DateOnly(2026, 10, 1), null, 10m), CancellationToken.None);

        _db.PurchasePlans.Add(new PurchasePlan
        {
            Code = "KHMH-013",
            ProjectCode = "DA-2026-013",
            Status = PurchasePlanStatuses.Draft,
        });
        await _db.SaveChangesAsync();

        var result = await _controller.Update("DA-2026-013", new UpdateProjectRequest(
            "Dự án 13", pmId, "PM", null, 10m, ProjectStatus.Active, NewProjectCode: "DA-2026-098"), CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Database.EnsureDeleted();
        _db.Dispose();
    }
}
