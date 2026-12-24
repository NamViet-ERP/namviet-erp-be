using System.Globalization;
using ClosedXML.Excel;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Api.Application.Mappers.Wms;

namespace NamViet.ERP.Api.Application.Services.Wms;

public interface IWmsVoucherExcelExportService
{
    byte[] BuildImportWorkbook(IReadOnlyList<ImportDto> rows, bool includePrices = true);
    byte[] BuildExportWorkbook(IReadOnlyList<ExportDto> rows);
    byte[] BuildSingleExportWorkbook(ExportDto voucher);
    byte[] BuildTransferWorkbook(IReadOnlyList<TransferDto> rows);
}

public sealed class WmsVoucherExcelExportService : IWmsVoucherExcelExportService
{
    public byte[] BuildImportWorkbook(IReadOnlyList<ImportDto> rows, bool includePrices = true)
    {
        using var workbook = new XLWorkbook();

        var summarySheet = workbook.Worksheets.Add("Tong hop phieu nhap");
        var summaryHeaders = includePrices
            ? new[]
            {
                "Mã chứng từ", "Ngày lập", "Ngày duyệt thực tế", "Số hóa đơn", "Trạng thái hóa đơn",
                "Kho dự án", "Mã PO", "NCC", "Tổng GT", "Trạng thái", "Người tạo", "Ghi chú"
            }
            : new[]
            {
                "Mã chứng từ", "Ngày lập", "Ngày duyệt thực tế", "Số hóa đơn", "Trạng thái hóa đơn",
                "Kho dự án", "Mã PO", "NCC", "Trạng thái", "Người tạo", "Ghi chú"
            };

        WriteTable(summarySheet, summaryHeaders, rows.Select(r =>
        {
            var approvedDate = FormatApprovedDate(r.ApprovedAt);
            var invoiceStatus = FormatInvoiceStatus(r.IsInvoiced);
            var invoiceNumber = r.InvoiceNumber ?? "";
            return includePrices
                ? new object?[]
                {
                    r.VoucherCode,
                    r.Date,
                    approvedDate,
                    invoiceNumber,
                    invoiceStatus,
                    r.Project ?? "",
                    r.ReferenceCode,
                    r.Supplier,
                    r.TotalValue,
                    r.Status,
                    r.CreatedBy,
                    r.Note,
                }
                : new object?[]
                {
                    r.VoucherCode,
                    r.Date,
                    approvedDate,
                    invoiceNumber,
                    invoiceStatus,
                    r.Project ?? "",
                    r.ReferenceCode,
                    r.Supplier,
                    r.Status,
                    r.CreatedBy,
                    r.Note,
                };
        }));

        var detailSheet = workbook.Worksheets.Add("Chi tiet vat tu nhap");
        var detailHeaders = includePrices
            ? new[]
            {
                "Mã chứng từ", "Ngày lập", "Ngày duyệt thực tế", "Trạng thái", "Trạng thái hóa đơn",
                "Số hóa đơn", "Kho dự án", "Mã PO", "NCC", "Mã vật tư", "Tên vật tư", "ĐVT",
                "Số lượng", "Đơn giá", "Thành tiền", "Ghi chú"
            }
            : new[]
            {
                "Mã chứng từ", "Ngày lập", "Ngày duyệt thực tế", "Trạng thái", "Trạng thái hóa đơn",
                "Số hóa đơn", "Kho dự án", "Mã PO", "NCC", "Mã vật tư", "Tên vật tư", "ĐVT",
                "Số lượng", "Ghi chú"
            };

        var detailRows = rows.SelectMany(r =>
        {
            var approvedDate = FormatApprovedDate(r.ApprovedAt);
            var invoiceStatus = FormatInvoiceStatus(r.IsInvoiced);
            var invoiceNumber = r.InvoiceNumber ?? "";
            return r.Items.Select(item =>
            {
                var supplier = !string.IsNullOrWhiteSpace(item.Supplier) ? item.Supplier : r.Supplier;
                var note = !string.IsNullOrWhiteSpace(item.Notes) ? item.Notes : r.Note;
                var lineAmount = WmsMapper.ComputeTransactionLineAmount(item.Qty, item.UnitPrice, item.KgPerUnit);
                return includePrices
                    ? new object?[]
                    {
                        r.VoucherCode,
                        r.Date,
                        approvedDate,
                        r.Status,
                        invoiceStatus,
                        invoiceNumber,
                        r.Project ?? "",
                        r.ReferenceCode,
                        supplier,
                        string.IsNullOrWhiteSpace(item.Sku) ? item.ProductId : item.Sku,
                        item.Name,
                        item.Unit,
                        item.Qty,
                        item.UnitPrice,
                        lineAmount,
                        note,
                    }
                    : new object?[]
                    {
                        r.VoucherCode,
                        r.Date,
                        approvedDate,
                        r.Status,
                        invoiceStatus,
                        invoiceNumber,
                        r.Project ?? "",
                        r.ReferenceCode,
                        supplier,
                        string.IsNullOrWhiteSpace(item.Sku) ? item.ProductId : item.Sku,
                        item.Name,
                        item.Unit,
                        item.Qty,
                        note,
                    };
            });
        });

        WriteTable(detailSheet, detailHeaders, detailRows);

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public byte[] BuildExportWorkbook(IReadOnlyList<ExportDto> rows) =>
        BuildWorkbook(
            "Phieu xuat",
            ["Mã chứng từ", "Ngày", "Kho dự án", "Khách hàng", "Mã đơn hàng", "Trạng thái", "Người tạo", "Ghi chú"],
            rows.Select(r => new object?[]
            {
                r.VoucherCode,
                r.Date,
                r.Project ?? "",
                r.Customer,
                r.SoCode,
                r.Status,
                r.CreatedBy,
                r.Note,
            }));

    public byte[] BuildSingleExportWorkbook(ExportDto voucher)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Phieu xuat kho");

        sheet.Cell(1, 1).Value = "CÔNG TY TNHH ĐẦU TƯ PHÁT TRIỂN KỸ THUẬT CÔNG NGHỆ NAM VIỆT";
        sheet.Range(1, 1, 1, 5).Merge().Style.Font.Bold = true;

        sheet.Cell(2, 1).Value = "PHIẾU XUẤT KHO";
        var titleRange = sheet.Range(2, 1, 2, 5).Merge();
        titleRange.Style.Font.Bold = true;
        titleRange.Style.Font.FontSize = 14;
        titleRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        var projectLabel = string.IsNullOrWhiteSpace(voucher.Project)
            ? voucher.WarehouseName
            : (string.IsNullOrWhiteSpace(voucher.ProjectName)
                ? voucher.Project
                : $"{voucher.Project} - {voucher.ProjectName}");

        var metadata = new (string Label, string Value)[]
        {
            ("Mã chứng từ", voucher.VoucherCode),
            ("Trạng thái", FormatApprovalStatusLabel(voucher.Status)),
            ("Kho dự án", projectLabel),
            ("Mã đơn hàng", voucher.SoCode),
            ("Khách hàng", voucher.Customer),
            ("Người lập", voucher.CreatedBy),
            ("Ngày", voucher.Date),
            ("Ghi chú", voucher.Note),
        };

        var rowIndex = 4;
        foreach (var (label, value) in metadata)
        {
            sheet.Cell(rowIndex, 1).Value = label;
            sheet.Cell(rowIndex, 1).Style.Font.Bold = true;
            sheet.Cell(rowIndex, 2).Value = value;
            sheet.Range(rowIndex, 2, rowIndex, 5).Merge();
            rowIndex++;
        }

        rowIndex++;
        var headers = new[] { "STT", "Mã VT", "Tên vật tư", "ĐVT", "SL" };
        for (var col = 0; col < headers.Length; col++)
        {
            var cell = sheet.Cell(rowIndex, col + 1);
            cell.Value = headers[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2FF");
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            cell.Style.Alignment.Horizontal = col is 0 or 4
                ? XLAlignmentHorizontalValues.Center
                : XLAlignmentHorizontalValues.Left;
        }
        rowIndex++;

        decimal totalQty = 0m;
        for (var i = 0; i < voucher.Items.Count; i++)
        {
            var item = voucher.Items[i];
            totalQty += item.Qty;

            sheet.Cell(rowIndex, 1).Value = i + 1;
            sheet.Cell(rowIndex, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            sheet.Cell(rowIndex, 2).Value = string.IsNullOrWhiteSpace(item.Sku) ? item.ProductId : item.Sku;
            sheet.Cell(rowIndex, 3).Value = item.Name;
            sheet.Cell(rowIndex, 4).Value = item.Unit;
            sheet.Cell(rowIndex, 5).Value = item.Qty;
            sheet.Cell(rowIndex, 5).Style.NumberFormat.Format = "#,##0.##";

            for (var col = 1; col <= 5; col++)
                sheet.Cell(rowIndex, col).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;

            rowIndex++;
        }

        sheet.Cell(rowIndex, 1).Value = "Tổng cộng";
        sheet.Range(rowIndex, 1, rowIndex, 4).Merge().Style.Font.Bold = true;
        sheet.Cell(rowIndex, 5).Value = totalQty;
        sheet.Cell(rowIndex, 5).Style.Font.Bold = true;
        sheet.Cell(rowIndex, 5).Style.NumberFormat.Format = "#,##0.##";
        for (var col = 1; col <= 5; col++)
            sheet.Cell(rowIndex, col).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;

        rowIndex += 2;
        sheet.Cell(rowIndex, 1).Value = "Người lập phiếu";
        sheet.Cell(rowIndex, 1).Style.Font.Bold = true;
        sheet.Cell(rowIndex, 3).Value = "Thủ kho";
        sheet.Cell(rowIndex, 3).Style.Font.Bold = true;
        sheet.Cell(rowIndex, 5).Value = "Người nhận hàng";
        sheet.Cell(rowIndex, 5).Style.Font.Bold = true;

        sheet.Columns().AdjustToContents();
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public byte[] BuildTransferWorkbook(IReadOnlyList<TransferDto> rows) =>
        BuildWorkbook(
            "Phieu chuyen",
            ["Mã chứng từ", "Ngày", "Kho nguồn", "Kho đích", "Dự án nguồn", "Dự án đích", "Mục đích xuất", "Trạng thái", "Người tạo", "Ghi chú"],
            rows.Select(r => new object?[]
            {
                r.VoucherCode,
                r.Date,
                r.FromWarehouseName,
                r.ToWarehouseName,
                r.Project ?? "",
                r.ToProject ?? "",
                r.ExportPurposeLabel ?? "",
                r.Status,
                r.CreatedBy,
                r.Note,
            }));

    private static string FormatApprovedDate(string? approvedAtIso)
    {
        if (string.IsNullOrWhiteSpace(approvedAtIso))
            return "";
        return DateTime.TryParse(
            approvedAtIso,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var dt)
            ? dt.ToString("dd/MM/yyyy")
            : approvedAtIso;
    }

    private static string FormatInvoiceStatus(bool isInvoiced) =>
        isInvoiced ? "Đã xuất hóa đơn" : "Chưa xuất hóa đơn";

    private static string FormatApprovalStatusLabel(string? status) => status?.ToLowerInvariant() switch
    {
        "approved" => "Đã duyệt",
        "rejected" => "Từ chối",
        "draft" => "Nháp",
        _ => "Chờ duyệt",
    };

    private static byte[] BuildWorkbook(string sheetName, string[] headers, IEnumerable<object?[]> dataRows)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(sheetName);
        WriteTable(sheet, headers, dataRows);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void WriteTable(IXLWorksheet sheet, string[] headers, IEnumerable<object?[]> dataRows)
    {
        for (var col = 0; col < headers.Length; col++)
        {
            var cell = sheet.Cell(1, col + 1);
            cell.Value = headers[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#EEF2FF");
            cell.Style.Border.BottomBorder = XLBorderStyleValues.Thin;
        }

        var rowIndex = 2;
        foreach (var row in dataRows)
        {
            for (var col = 0; col < row.Length; col++)
            {
                var value = row[col];
                if (value is decimal or double or float or int or long)
                {
                    sheet.Cell(rowIndex, col + 1).Value = Convert.ToDecimal(value);
                    sheet.Cell(rowIndex, col + 1).Style.NumberFormat.Format = "#,##0.##";
                }
                else
                {
                    sheet.Cell(rowIndex, col + 1).Value = value?.ToString() ?? "";
                }
            }
            rowIndex++;
        }

        sheet.Columns().AdjustToContents();
    }
}
