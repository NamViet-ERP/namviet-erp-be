using NamViet.ERP.Api.Application.Dtos.Purchasing;
using NamViet.ERP.Modules.Warehouse.Application.Helpers;
using NamViet.ERP.Modules.Warehouse.Domain.Entities;
using System.Text.Json;
using NamViet.ERP.SharedKernel.Time;

namespace NamViet.ERP.Api.Application.Mappers.Purchasing;

public static class PurchasingMapper
{
    public static PurchasePlanDto ToPlanDto(PurchasePlan plan, decimal? paidTotal = null, bool isUsed = false) => new(
        plan.Code,
        plan.ProjectCode,
        plan.Project?.ProjectName,
        plan.CreatedAt,
        plan.BudgetTotal,
        plan.ProposalTotal,
        plan.PurchaseTotal,
        paidTotal ?? plan.PaidTotal,
        plan.Status,
        plan.Kind,
        plan.Note,
        plan.CreatedByName,
        plan.RejectReason,
        plan.RemadeFromCode,
        plan.RemadeToCode,
        plan.L1ApprovedByName,
        plan.L1ApprovedAt,
        plan.L2ApprovedByName,
        plan.L2ApprovedAt,
        plan.RevisionNumber,
        plan.RootPlanCode,
        plan.SupersedesPlanCode,
        plan.SupersededByPlanCode,
        plan.IsLatestRevision,
        TargetScope: plan.TargetScope,
        TargetWarehouseId: plan.TargetWarehouseId,
        IsUsed: isUsed,
        CurrentRevisionNumber: plan.CurrentRevisionNumber > 0 ? plan.CurrentRevisionNumber : 1);

    public static PurchasePlanDetailDto ToPlanDetailDto(
        PurchasePlan plan,
        decimal? paidTotal = null,
        IReadOnlyDictionary<int, decimal>? pendingOrderedByLineId = null,
        IReadOnlyDictionary<int, List<PurchasePlanLinePoDto>>? posByLineId = null,
        IReadOnlyList<PurchasePlanRelatedPoDto>? relatedOrders = null,
        bool isUsed = false,
        MaterialSortOrderPlan? sortPlan = null)
    {
        var orderedLines = plan.Lines.OrderBy(l => l.LineNo).ToList();
        var shouldReorder = sortPlan is { HasActiveRules: true };
        var displayLines = shouldReorder
            ? sortPlan!.Sort(
                orderedLines,
                l => l.MaterialCode,
                l => MaterialSortOrderPlan.IsNonMaterialLine(l.LineType, l.MaterialCode))
            : orderedLines;

        return new(
            plan.Code,
            plan.ProjectCode,
            plan.Project?.ProjectName,
            plan.CreatedAt,
            plan.UpdatedAt,
            plan.BudgetTotal,
            plan.ProposalTotal,
            plan.PurchaseTotal,
            paidTotal ?? plan.PaidTotal,
            plan.Status,
            plan.Kind,
            plan.Note,
            plan.CreatedByName,
            displayLines
                .Select((l, idx) =>
                {
                    var dto = ToPlanLineDto(
                        l,
                        pendingOrderedByLineId != null && pendingOrderedByLineId.TryGetValue(l.Id, out var pending)
                            ? Math.Max(0m, l.Quantity - l.OrderedQty - l.FactoryIssuedQty - l.GeneralIssuedQty - pending)
                            : l.RemainingOrderableQty,
                        posByLineId != null && posByLineId.TryGetValue(l.Id, out var pos) ? pos : null);
                    return shouldReorder ? dto with { LineNo = idx + 1 } : dto;
                })
                .ToList(),
            plan.SubmittedAt,
            plan.L1ApprovedByName,
            plan.L1ApprovedAt,
            plan.L2ApprovedByName,
            plan.L2ApprovedAt,
            plan.RejectedByName,
            plan.RejectedAt,
            plan.RejectReason,
            plan.RemadeFromCode,
            plan.RemadeToCode,
            relatedOrders?.ToList(),
            plan.RevisionNumber,
            plan.RootPlanCode,
            plan.SupersedesPlanCode,
            plan.SupersededByPlanCode,
            plan.IsLatestRevision,
            TargetScope: plan.TargetScope,
            TargetWarehouseId: plan.TargetWarehouseId,
            IsUsed: isUsed,
            CurrentRevisionNumber: plan.CurrentRevisionNumber > 0 ? plan.CurrentRevisionNumber : 1);
    }

    public static PurchasePlanLineDto ToPlanLineDto(PurchasePlanLine line) =>
        ToPlanLineDto(line, line.RemainingOrderableQty);

    public static PurchasePlanLineDto ToPlanLineDto(
        PurchasePlanLine line,
        decimal remainingOrderableQty,
        IReadOnlyList<PurchasePlanLinePoDto>? pos = null) => new(
        line.Id,
        line.LineNo,
        line.SystemName,
        line.Category,
        line.MaterialCode,
        line.ProductName,
        line.Spec,
        line.Unit,
        line.Quantity,
        line.KgPerUnit,
        line.LineNote,
        line.PurchaseStatus,
        line.StatusNote,
        line.BudgetUnitPrice,
        line.BudgetAmount,
        line.ProposalKgPerUnit,
        line.ProposalUnitPrice,
        line.ProposalAmount,
        line.ProposalSupplierName,
        line.ProposalNote,
        line.ProposalStatus,
        line.RequiredDate,
        line.OrderedDate,
        line.ExpectedDeliveryDate,
        line.ActualReceiptDate,
        line.DeliveryNote,
        line.PurchaseKgPerUnit,
        line.PurchaseUnitPrice,
        line.PurchaseAmount,
        line.PurchaseSupplierName,
        line.PurchaseNote,
        line.SelectedUnitPrice,
        line.SelectedAmount,
        line.SelectedSupplierName,
        line.SelectionReason,
        line.OrderedQty,
        line.ReceivedQty,
        line.DefectQty,
        remainingOrderableQty,
        line.Quotes
            .OrderBy(q => q.SortOrder)
            .Select(q => new PurchasePlanLineQuoteDto(
                q.Id, q.SortOrder, q.KgPerUnit, q.UnitPrice, q.Amount, q.SupplierName, q.Note, q.Status))
            .ToList(),
        pos?.ToList(),
        line.LineType ?? PurchasePlanLineTypes.Material,
        line.Description,
        line.SourcePlanLineId,
        line.SelectedKgPerUnit,
        line.FactoryIssuedQty,
        line.GeneralIssuedQty,
        line.MaterialGroup);

    public static PurchaseOrderDto ToOrderDto(PurchaseOrder order)
    {
        var (planTotal, varianceAmount, variancePercent) = ComputeOrderPriceComparison(order);
        var vatAmount = ComputeOrderVatAmount(order.Items);
        var totalAfterVat = Math.Round(order.TotalAmount + vatAmount, 2);
        return new(
            order.Code,
            order.PlanCode,
            order.ProjectCode,
            order.Project?.ProjectName,
            order.SupplierId,
            order.SupplierNameSnapshot ?? order.Supplier?.SupplierName,
            order.OrderDate,
            order.CreatedAt,
            order.TotalAmount,
            order.ApprovalStatus,
            order.OrderPlacementStatus,
            order.DeliveryStatus,
            order.PaymentStatus,
            ComputePaymentWarning(order),
            order.Note,
            order.SupplierPaymentTermsDays,
            order.PaymentDueDate,
            order.ApprovedByName,
            order.ApprovedAt,
            order.PlacedByName,
            order.PlacedAt,
            order.CreatedByName,
            order.TargetScope,
            order.TargetWarehouseId,
            order.SubmittedByName,
            order.SubmittedAt,
            order.L1ApprovedByName,
            order.L1ApprovedAt,
            order.L2ApprovedByName,
            order.L2ApprovedAt,
            order.RejectedByName,
            order.RejectedAt,
            order.RejectReason,
            planTotal,
            varianceAmount,
            variancePercent,
            order.CurrentRevisionNumber,
            vatAmount,
            totalAfterVat);
    }

    public static PurchaseOrderDetailDto ToOrderDetailDto(
        PurchaseOrder order,
        MaterialSortOrderPlan? sortPlan = null)
    {
        var orderedItems = order.Items.OrderBy(i => i.Id).ToList();
        var displayItems = sortPlan is { HasActiveRules: true }
            ? sortPlan.Sort(
                orderedItems,
                i => i.MaterialCode,
                i => MaterialSortOrderPlan.IsNonMaterialLine(i.PlanLine?.LineType, i.MaterialCode))
            : orderedItems;

        var (planTotal, varianceAmount, variancePercent) = ComputeOrderPriceComparison(order);
        var vatAmount = ComputeOrderVatAmount(order.Items);
        var totalAfterVat = Math.Round(order.TotalAmount + vatAmount, 2);
        return new(
            order.Code,
            order.PlanCode,
            order.ProjectCode,
            order.Project?.ProjectName,
            order.SupplierId,
            order.SupplierNameSnapshot ?? order.Supplier?.SupplierName,
            order.OrderDate,
            order.CreatedAt,
            order.UpdatedAt,
            order.TotalAmount,
            order.ApprovalStatus,
            order.OrderPlacementStatus,
            order.DeliveryStatus,
            order.PaymentStatus,
            ComputePaymentWarning(order),
            order.Note,
            order.SupplierPaymentTermsDays,
            order.PaymentDueDate,
            order.ApprovedByName,
            order.ApprovedAt,
            order.PlacedByName,
            order.PlacedAt,
            order.CreatedByName,
            displayItems.Select(ToOrderLineDto).ToList(),
            order.Installments
                .OrderBy(i => i.StageNumber)
                .Select(ToInstallmentDto)
                .ToList(),
            order.Supplier?.TaxCode,
            order.TargetScope,
            order.TargetWarehouseId,
            order.SubmittedByName,
            order.SubmittedAt,
            order.L1ApprovedByName,
            order.L1ApprovedAt,
            order.L2ApprovedByName,
            order.L2ApprovedAt,
            order.RejectedByName,
            order.RejectedAt,
            order.RejectReason,
            planTotal,
            varianceAmount,
            variancePercent,
            order.CurrentRevisionNumber,
            vatAmount,
            totalAfterVat);
    }

    public static PurchaseOrderInstallmentDto ToInstallmentDto(PurchaseOrderInstallment installment) => new(
        installment.Id,
        installment.StageNumber,
        installment.Percent,
        installment.Status,
        DeserializeDocTypes(installment.RequiredDocTypes),
        installment.Documents
            .OrderByDescending(d => d.UploadedAt)
            .Select(d => new PurchaseOrderInstallmentDocumentDto(
                d.Id,
                d.InstallmentId,
                d.DocType,
                d.FileName,
                d.ContentType,
                d.StoragePath,
                d.UploadedAt,
                d.UploadedByName))
            .ToList());

    /// <summary>
    /// In-memory only: unpaid/partial/overdue past due date → warning (does not persist).
    /// </summary>
    public static bool ComputePaymentWarning(PurchaseOrder order)
    {
        if (order.PaymentWarning)
            return true;

        if (string.Equals(order.PaymentStatus, PurchaseOrderPaymentStatuses.Paid, StringComparison.OrdinalIgnoreCase))
            return false;

        if (order.PaymentDueDate is null)
            return false;

        var today = VietnamClock.Today;
        return order.PaymentDueDate.Value < today;
    }

    public static decimal ComputePoLineAmount(decimal qty, decimal unitPrice, decimal? kgPerUnit) =>
        Math.Round(kgPerUnit is > 0m ? qty * kgPerUnit.Value * unitPrice : qty * unitPrice, 2);

    public static decimal ComputeLineVatAmount(decimal lineAmount, decimal vatPercent) =>
        vatPercent > 0m
            ? Math.Round(lineAmount * vatPercent / 100m, 2, MidpointRounding.AwayFromZero)
            : 0m;

    public static decimal ComputeOrderVatAmount(IEnumerable<PurchaseOrderItem> items) =>
        Math.Round(
            items.Sum(i => ComputeLineVatAmount(
                ComputePoLineAmount(i.Ordered, i.PoPrice, i.KgPerUnit),
                i.VatPercent)),
            2);

    public static decimal? ResolvePlanLineKgPerUnit(PurchasePlanLine? line)
    {
        if (line is null) return null;
        if (string.Equals(line.LineType, PurchasePlanLineTypes.Service, StringComparison.OrdinalIgnoreCase)
            || string.Equals(line.LineType, PurchasePlanLineTypes.Expense, StringComparison.OrdinalIgnoreCase))
            return null;
        if (line.PurchaseUnitPrice is not null)
            return line.PurchaseKgPerUnit is > 0m ? line.PurchaseKgPerUnit : null;
        if (line.SelectedUnitPrice is not null)
            return line.SelectedKgPerUnit is > 0m ? line.SelectedKgPerUnit : null;
        if (line.ProposalUnitPrice is not null)
            return line.ProposalKgPerUnit is > 0m ? line.ProposalKgPerUnit : null;
        if (line.BudgetUnitPrice is not null)
            return line.KgPerUnit is > 0m ? line.KgPerUnit : null;
        return (line.PurchaseKgPerUnit ?? line.SelectedKgPerUnit ?? line.ProposalKgPerUnit ?? line.KgPerUnit) is > 0m
            ? (line.PurchaseKgPerUnit ?? line.SelectedKgPerUnit ?? line.ProposalKgPerUnit ?? line.KgPerUnit)
            : null;
    }

    public static decimal ResolvePlanUnitPrice(PurchaseOrderItem item) =>
        item.PlanLine?.PurchaseUnitPrice
        ?? item.PlanLine?.SelectedUnitPrice
        ?? item.PlanLine?.ProposalUnitPrice
        ?? item.PlanLine?.BudgetUnitPrice
        ?? (item.EstPrice > 0m ? item.EstPrice : 0m);

    public static (decimal PlanTotalAmount, decimal PriceVarianceAmount, decimal? PriceVariancePercent) ComputeOrderPriceComparison(
        PurchaseOrder order)
    {
        var planTotal = Math.Round(
            order.Items.Sum(i => ComputePoLineAmount(
                i.Ordered,
                ResolvePlanUnitPrice(i),
                ResolvePlanLineKgPerUnit(i.PlanLine) ?? (i.KgPerUnit is > 0m ? i.KgPerUnit : null))),
            2);
        var varianceAmount = Math.Round(order.TotalAmount - planTotal, 2);
        decimal? variancePercent = planTotal > 0m
            ? Math.Round(varianceAmount / planTotal * 100m, 2)
            : null;
        return (planTotal, varianceAmount, variancePercent);
    }

    public static PurchaseOrderLineDto ToOrderLineDto(PurchaseOrderItem item)
    {
        var planKgPerUnit = ResolvePlanLineKgPerUnit(item.PlanLine) ?? (item.KgPerUnit is > 0m ? item.KgPerUnit : null);
        var lineAmount = ComputePoLineAmount(item.Ordered, item.PoPrice, item.KgPerUnit);
        var planUnitPrice = ResolvePlanUnitPrice(item);
        var planLineAmount = ComputePoLineAmount(item.Ordered, planUnitPrice, planKgPerUnit);
        var priceVarianceAmount = Math.Round(lineAmount - planLineAmount, 2);
        var vatPercent = item.VatPercent;
        var vatAmount = ComputeLineVatAmount(lineAmount, vatPercent);
        var totalAfterVat = Math.Round(lineAmount + vatAmount, 2);

        return new(
            item.Id,
            item.PlanLineId,
            item.MaterialCode,
            item.Sku,
            item.Name,
            item.Spec,
            item.Unit,
            item.Ordered,
            item.Received,
            item.PoPrice,
            item.EstPrice,
            lineAmount,
            item.ExpectedDeliveryDate,
            item.Note,
            item.WarrantyMonths,
            string.IsNullOrWhiteSpace(item.WarrantyAnchorType) ? "delivery" : item.WarrantyAnchorType,
            item.PlanLine?.LineType ?? PurchasePlanLineTypes.Material,
            item.AcceptedServiceQty,
            item.ServiceAcceptanceNote,
            item.ServiceAcceptedAt,
            item.ServiceAcceptedByName,
            planUnitPrice,
            planLineAmount,
            item.PlanLine?.BudgetUnitPrice,
            priceVarianceAmount,
            item.KgPerUnit,
            planKgPerUnit,
            vatPercent,
            vatAmount,
            totalAfterVat);
    }

    public static PurchasePaymentDto ToPaymentDto(PurchasePayment payment) => new(
        payment.Code,
        payment.PoCode,
        payment.StageNumber,
        payment.SupplierId,
        payment.SupplierNameSnapshot ?? payment.Supplier?.SupplierName,
        payment.InvoiceNo,
        payment.Amount,
        payment.DueDate,
        payment.Status,
        payment.Note,
        payment.CreatedAt,
        payment.CreatedByName,
        payment.PaidAt,
        payment.PaidByName,
        payment.PreVatAmount,
        payment.VatPercent,
        payment.VatAmount,
        string.IsNullOrWhiteSpace(payment.VatScope) ? "stage" : payment.VatScope,
        DeserializeVatLines(payment.VatLinesJson),
        payment.VatBasePercent);

    private static IReadOnlyList<PurchasePaymentVatLineDto>? DeserializeVatLines(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<List<PurchasePaymentVatLineDto>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> DeserializeDocTypes(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
