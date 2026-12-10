using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Api.Application.Services.Wms;
using NamViet.ERP.Api.Controllers.Purchasing;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using NamViet.ERP.Modules.Warehouse.Domain.Enums;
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

    [Fact]
    public async Task List_WithNullDaysAhead_IncludesPendingReceiptWithoutExpectedDateAsUnscheduled()
    {
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-NK-01",
            ProjectName = "Dự án NK Dự Kiến",
        });

        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-THEP-16",
            MaterialName = "Thép D16 Hòa Phát",
            Unit = "Cây",
        });

        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-0002",
            TransactionType = TransactionType.Import,
            ApprovalStatus = ApprovalStatus.Pending,
            IsDirectProcurement = false,
            ProjectCode = "DA-NK-01",
            CreatedByName = "Thủ kho A",
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-0002",
                    MaterialCode = "VT-THEP-16",
                    MaterialNameSnapshot = "Thép D16 Hòa Phát",
                    UnitSnapshot = "Cây",
                    Quantity = 25,
                    PlannedQuantity = 25,
                },
            ],
        });

        await _db.SaveChangesAsync();

        var actionResult = await _controller.List(daysAhead: null);
        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var response = Assert.IsType<ArrivalPlanListResponse>(ok.Value);

        Assert.Null(response.DaysAhead);
        Assert.Null(response.WindowFrom);
        Assert.Null(response.WindowTo);

        var project = Assert.Single(response.Projects);
        Assert.Equal("DA-NK-01", project.ProjectCode);
        Assert.Equal(1, project.UnscheduledCount);

        var line = Assert.Single(project.Lines);
        Assert.Equal("NK-0002", line.PendingReceiptCode);
        Assert.Equal(ArrivalPlanLineStatuses.Unscheduled, line.LineStatus);
        Assert.Null(line.ExpectedDeliveryDate);
        Assert.Equal("pending_receipt", line.SourceType);
        Assert.Equal(25, line.RemainingQty);
    }

    [Fact]
    public async Task List_WithDaysAhead7_ExcludesUnscheduledAndIncludesWithin7Days()
    {
        var today = VietnamClock.Today;
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-WIN-01",
            ProjectName = "Dự án Cửa sổ 7 ngày",
        });

        _db.Materials.Add(new Material
        {
            MaterialCode = "VT-XI-MANG",
            MaterialName = "Xi măng PCB40",
            Unit = "Bao",
        });

        // Unscheduled pending receipt
        _db.WarehouseTransactions.Add(new WarehouseTransaction
        {
            Id = Guid.NewGuid(),
            TicketCode = "NK-0003",
            TransactionType = TransactionType.Import,
            ApprovalStatus = ApprovalStatus.Pending,
            IsDirectProcurement = false,
            ProjectCode = "DA-WIN-01",
            CreatedByName = "Thủ kho A",
            Items =
            [
                new WarehouseTransactionItem
                {
                    TicketCode = "NK-0003",
                    MaterialCode = "VT-XI-MANG",
                    MaterialNameSnapshot = "Xi măng PCB40",
                    UnitSnapshot = "Bao",
                    Quantity = 50,
                    PlannedQuantity = 50,
                },
            ],
        });

        // Plan line due in 3 days
        _db.PurchasePlans.Add(new PurchasePlan
        {
            Code = "KHMH-WIN-01",
            ProjectCode = "DA-WIN-01",
            Status = PurchasePlanStatuses.Approved,
        });
        _db.PurchasePlanLines.Add(new PurchasePlanLine
        {
            PlanCode = "KHMH-WIN-01",
            LineNo = 1,
            ProductName = "Cát vàng xây dựng",
            Unit = "m3",
            Quantity = 12,
            ReceivedQty = 0,
            ExpectedDeliveryDate = today.AddDays(3),
        });

        await _db.SaveChangesAsync();

        var actionResult = await _controller.List(daysAhead: 7);
        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var response = Assert.IsType<ArrivalPlanListResponse>(ok.Value);

        Assert.Equal(7, response.DaysAhead);
        Assert.NotNull(response.WindowFrom);
        Assert.NotNull(response.WindowTo);

        var lines = response.Projects.SelectMany(p => p.Lines).ToList();
        var line = Assert.Single(lines);
        Assert.Equal("Cát vàng xây dựng", line.ProductName);
        Assert.Equal(ArrivalPlanLineStatuses.Upcoming, line.LineStatus);
        Assert.Equal(today.AddDays(3), line.ExpectedDeliveryDate);
    }

    [Fact]
    public async Task List_OverduePoAndPlanLines_ReturnOverdueStatusWithPositiveDelayDays()
    {
        var today = VietnamClock.Today;
        _db.Projects.Add(new Project
        {
            ProjectCode = "DA-LATE-01",
            ProjectName = "Dự án Trễ Hạn",
        });

        _db.PurchasePlans.Add(new PurchasePlan
        {
            Code = "KHMH-LATE-01",
            ProjectCode = "DA-LATE-01",
            Status = PurchasePlanStatuses.Approved,
        });

        var planLineCoveredByPo = new PurchasePlanLine
        {
            PlanCode = "KHMH-LATE-01",
            LineNo = 1,
            ProductName = "Thép hình I200",
            Unit = "Cây",
            Quantity = 10,
            OrderedQty = 10,
            ReceivedQty = 0,
            ExpectedDeliveryDate = today.AddDays(-5),
        };
        var planLineStandalone = new PurchasePlanLine
        {
            PlanCode = "KHMH-LATE-01",
            LineNo = 2,
            ProductName = "Bu lông neo M24",
            Unit = "Bộ",
            Quantity = 40,
            ReceivedQty = 0,
            ExpectedDeliveryDate = today.AddDays(-2),
        };
        _db.PurchasePlanLines.AddRange(planLineCoveredByPo, planLineStandalone);
        await _db.SaveChangesAsync();

        _db.PurchaseOrders.Add(new PurchaseOrder
        {
            Code = "PO-LATE-01",
            ProjectCode = "DA-LATE-01",
            PlanCode = "KHMH-LATE-01",
            ApprovalStatus = PurchaseOrderApprovalStatuses.Approved,
            Items =
            [
                new PurchaseOrderItem
                {
                    PoCode = "PO-LATE-01",
                    PlanLineId = planLineCoveredByPo.Id,
                    Name = "Thép hình I200",
                    Unit = "Cây",
                    Ordered = 10,
                    Received = 0,
                    Defected = 0,
                    ExpectedDeliveryDate = today.AddDays(-5),
                },
            ],
        });
        await _db.SaveChangesAsync();

        var actionResult = await _controller.List(daysAhead: null);
        var ok = Assert.IsType<OkObjectResult>(actionResult.Result);
        var response = Assert.IsType<ArrivalPlanListResponse>(ok.Value);

        var project = Assert.Single(response.Projects);
        Assert.Equal(2, project.OverdueCount);
        Assert.Equal(2, project.Lines.Count); // No duplicate for planLineCoveredByPo

        var poLine = Assert.Single(project.Lines, l => l.PoCode == "PO-LATE-01");
        Assert.Equal(ArrivalPlanLineStatuses.Overdue, poLine.LineStatus);
        Assert.Equal(5, poLine.DelayDays);
        Assert.Equal("po", poLine.SourceType);

        var planOnlyLine = Assert.Single(project.Lines, l => l.PoCode is null);
        Assert.Equal(ArrivalPlanLineStatuses.Overdue, planOnlyLine.LineStatus);
        Assert.Equal(2, planOnlyLine.DelayDays);
        Assert.Equal("plan", planOnlyLine.SourceType);
    }
}
