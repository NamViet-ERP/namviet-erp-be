using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Infrastructure.Persistence;
using NamViet.ERP.SharedKernel.Authorization;
using NamViet.ERP.SharedKernel.Interfaces;
using NamViet.ERP.SharedKernel.Time;

namespace NamViet.ERP.Tests.Purchasing;

public class ArrivalPlansControllerTests : IDisposable
{
    private readonly WarehouseDbContext _db;
    private readonly ICurrentUser _user = new AdminTestUser();
    private readonly ArrivalPlansController _controller;

    private sealed class AdminTestUser : ICurrentUser
    {
        public Guid Id => Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        public string Email => "admin@namviet.vn";
        public string Name => "Test Admin";
        public string EmployeeCode => "NV-ADMIN";
        public int? EmployeeId => null;
        public IReadOnlyList<string> Roles => [RolePermissionTemplates.AdminRole];
        public IReadOnlyList<string> Permissions => PermissionCatalog.All.ToList();
        public bool IsAuthenticated => true;
        public bool IsInRole(string role) => Roles.Contains(role);
        public bool HasPermission(string permission) => Permissions.Contains(permission);
    }

    public ArrivalPlansControllerTests()
    {
        var options = new DbContextOptionsBuilder<WarehouseDbContext>()
            .UseInMemoryDatabase($"arrival-plans-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new WarehouseDbContext(options);
        _controller = new ArrivalPlansController(_db, _user, new ProjectWarehouseAccessService(_db, _user));
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task List_ExcludesDraftRejectedPendingAndClosedPlans_IncludesOnlyApprovedPlans()
    {
        var today = VietnamClock.Today;
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-001",
            ProjectName = "Dự án A",
        });

        var statuses = new[]
        {
            (Code: "KHMH-DRAFT", Status: PurchasePlanStatuses.Draft),
            (Code: "KHMH-P1", Status: PurchasePlanStatuses.PendingL1),
            (Code: "KHMH-P2", Status: PurchasePlanStatuses.PendingL2),
            (Code: "KHMH-REJ", Status: PurchasePlanStatuses.Rejected),
            (Code: "KHMH-CLS", Status: PurchasePlanStatuses.Closed),
            (Code: "KHMH-SUP", Status: PurchasePlanStatuses.Superseded),
            (Code: "KHMH-APP", Status: PurchasePlanStatuses.Approved),
            (Code: "KHMH-LEG", Status: PurchasePlanStatuses.ActiveLegacy),
        };

        foreach (var item in statuses)
        {
            _db.PurchasePlans.Add(new PurchasePlan
            {
                Code = item.Code,
                ProjectCode = "DA-001",
                Status = item.Status,
            });
            _db.PurchasePlanLines.Add(new PurchasePlanLine
            {
                PlanCode = item.Code,
                LineNo = 1,
                ProductName = $"Vật tư {item.Code}",
                Unit = "Cái",
                Quantity = 10,
                ReceivedQty = 0,
                ExpectedDeliveryDate = today.AddDays(1),
            });
        }
        await _db.SaveChangesAsync();

        var actionResult = await _controller.List();
        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var response = Assert.IsType<ArrivalPlanListResponse>(ok.Value);

        var returnedPlanCodes = response.Projects
            .SelectMany(p => p.Lines)
            .Select(l => l.PlanCode)
            .OrderBy(c => c)
            .ToList();

        Assert.Equal(["KHMH-APP", "KHMH-LEG"], returnedPlanCodes);
    }

    [Fact]
    public async Task List_IncludesPartiallyReceivedApprovedLine_EvenWhenActualReceiptDateIsSet()
    {
        var today = VietnamClock.Today;
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-002",
            ProjectName = "Dự án B",
        });

        _db.PurchasePlans.Add(new PurchasePlan
        {
            Code = "KHMH-PARTIAL",
            ProjectCode = "DA-002",
            Status = PurchasePlanStatuses.Approved,
        });

        _db.PurchasePlanLines.AddRange(
            new PurchasePlanLine
            {
                PlanCode = "KHMH-PARTIAL",
                LineNo = 1,
                ProductName = "Ống thép D50",
                Unit = "Cây",
                Quantity = 10,
                ReceivedQty = 4,
                ActualReceiptDate = today,
                ExpectedDeliveryDate = today.AddDays(2),
            },
            new PurchasePlanLine
            {
                PlanCode = "KHMH-PARTIAL",
                LineNo = 2,
                ProductName = "Van bướm DN50",
                Unit = "Cái",
                Quantity = 5,
                ReceivedQty = 5,
                ActualReceiptDate = today,
                ExpectedDeliveryDate = today.AddDays(2),
            });

        await _db.SaveChangesAsync();

        var actionResult = await _controller.List();
        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var response = Assert.IsType<ArrivalPlanListResponse>(ok.Value);

        var lines = response.Projects.SelectMany(p => p.Lines).ToList();
        var line = Assert.Single(lines);
        Assert.Equal("Ống thép D50", line.ProductName);
        Assert.Equal(6, line.RemainingQty);
    }
}
