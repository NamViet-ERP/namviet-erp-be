using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using NamViet.ERP.Api.Controllers;
using NamViet.ERP.Modules.Warehouse.Application.DTOs;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;

namespace NamViet.ERP.Tests.Warehouse;

public class ProjectCodeRenameTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly ProjectsController _controller;

    public ProjectCodeRenameTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"proj-rename-{Guid.NewGuid():N}")
            .Options;
        _db = new WarehouseDbContext(options);

        _controller = new ProjectsController(
            _db,
            null!,
            null!,
            new InlineValidator<CreateProjectRequest>(),
            new InlineValidator<UpdateProjectRequest>());
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        _db.Dispose();
    }

    [Fact]
    public async Task Update_WithNewProjectCode_WhenUnused_RenamesProjectKeepersAndWarehouse()
    {
        var pmId = Guid.NewGuid();
        var keeperId = Guid.NewGuid();
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-OLD",
            ProjectName = "Dự án Cũ",
            ProjectType = ProjectType.Project,
            PmId = pmId,
            PmName = "Trần Văn B",
            StartDate = new DateOnly(2026, 1, 1),
            Status = ProjectStatus.Active,
        });
        _db.ProjectWarehouseKeepers.Add(new ProjectWarehouseKeeper
        {
            ProjectCode = "DA-OLD",
            UserId = keeperId,
            DisplayName = "Thủ kho 1",
        });
        _db.WmsWarehouses.Add(new WmsWarehouse
        {
            Id = "DA-OLD",
            Code = "DA-OLD",
            Name = "Dự án Cũ",
            Group = "Kho dự án",
            Status = "active",
        });
        await _db.SaveChangesAsync();

        var result = await _controller.Update("DA-OLD", new UpdateProjectRequest(
            ProjectName: "Dự án Mới",
            PmId: pmId,
            PmName: "Trần Văn B",
            EndDate: null,
            MaterialBudget: 500_000_000m,
            Status: ProjectStatus.Active,
            WarehouseKeepers: [new ProjectWarehouseKeeperDto(keeperId, "Thủ kho 1")],
            NewProjectCode: "DA-NEW"), CancellationToken.None);

        Assert.IsType<NoContentResult>(result);
        Assert.False(await _db.Projects.AnyAsync(p => p.ProjectCode == "DA-OLD"));
        var renamed = await _db.Projects.FirstOrDefaultAsync(p => p.ProjectCode == "DA-NEW");
        Assert.NotNull(renamed);
        Assert.Equal("Dự án Mới", renamed!.ProjectName);

        var keeper = await _db.ProjectWarehouseKeepers.FirstOrDefaultAsync(k => k.ProjectCode == "DA-NEW");
        Assert.NotNull(keeper);
        Assert.Equal(keeperId, keeper!.UserId);

        var wh = await _db.WmsWarehouses.FirstOrDefaultAsync(w => w.Id == "DA-NEW");
        Assert.NotNull(wh);
        Assert.Equal("DA-NEW", wh!.Code);
        Assert.Equal("Dự án Mới", wh.Name);
    }

    [Fact]
    public async Task Update_WithDuplicateNewProjectCode_ReturnsConflict()
    {
        var pmId = Guid.NewGuid();
        _db.Projects.AddRange(
            new Project { ProjectCode = "DA-1", ProjectName = "DA 1", PmId = pmId, PmName = "A", StartDate = new DateOnly(2026, 1, 1) },
            new Project { ProjectCode = "DA-2", ProjectName = "DA 2", PmId = pmId, PmName = "A", StartDate = new DateOnly(2026, 1, 1) });
        await _db.SaveChangesAsync();

        var result = await _controller.Update("DA-1", new UpdateProjectRequest(
            ProjectName: "DA 1",
            PmId: pmId,
            PmName: "A",
            EndDate: null,
            MaterialBudget: 0m,
            Status: ProjectStatus.Active,
            NewProjectCode: "DA-2"), CancellationToken.None);

        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public async Task Update_WithNewProjectCode_WhenInUse_ReturnsConflict()
    {
        var pmId = Guid.NewGuid();
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-USED",
            ProjectName = "DA Used",
            PmId = pmId,
            PmName = "A",
            StartDate = new DateOnly(2026, 1, 1),
        });
        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-USED-1",
            PlanCode = "KHMH-1",
            ProjectCode = "DA-USED",
            OrderDate = new DateOnly(2026, 12, 1),
        });
        await _db.SaveChangesAsync();

        var result = await _controller.Update("DA-USED", new UpdateProjectRequest(
            ProjectName: "DA Used",
            PmId: pmId,
            PmName: "A",
            EndDate: null,
            MaterialBudget: 0m,
            Status: ProjectStatus.Active,
            NewProjectCode: "DA-RENAMED"), CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal("Không thể đổi mã dự án đã phát sinh giao dịch.", conflict.Value);
    }
}
