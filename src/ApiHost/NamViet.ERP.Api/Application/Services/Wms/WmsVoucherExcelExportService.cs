using System.Globalization;
using ClosedXML.Excel;
using NamViet.ERP.Api.Application.Dtos.Wms;
using NamViet.ERP.Modules.Warehouse.Domain;
using NamViet.ERP.SharedKernel.Time;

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
        var sheet = workbook.Worksheets.Add("File nhập kho misa");

        var headers = includePrices
            ? new[]
            {
                "Ngày", "Phiếu NK", "Nhà cung cấp", "Số hóa đơn", "Tên hàng hóa",
                "Mã hàng hóa", "ĐVT", "S.LG", "Đơn giá", "Thành tiền", "Công trình"
            }
            : new[]
            {
                "Ngày", "Phiếu NK", "Nhà cung cấp", "Số hóa đơn", "Tên hàng hóa",
                "Mã hàng hóa", "ĐVT", "S.LG", "Công trình"
            };

        for (var col = 0; col < headers.Length; col++)
        {
            var cell = sheet.Cell(1, col + 1);
            cell.Value = headers[col];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#CCCCFF");
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }

        var rowIndex = 2;
        foreach (var r in rows.Where(x => string.Equals(x.Status, "approved", StringComparison.OrdinalIgnoreCase)))
        {
            var approvedDate = ResolveApprovedVietnamDate(r.ApprovedAt, r.Date);
            var projectOrWarehouse = !string.IsNullOrWhiteSpace(r.Project)
                ? r.Project
                : (string.Equals(r.WarehouseId, WmsWarehouseIds.Factory, StringComparison.OrdinalIgnoreCase)
                    ? "Kho vật tư phụ"
                    : "Kho tồn");

            foreach (var item in r.Items)
            {
                var supplier = !string.IsNullOrWhiteSpace(item.Supplier) ? item.Supplier : r.Supplier;
                var sku = !string.IsNullOrWhiteSpace(item.Sku) ? item.Sku : item.ProductId;

                if (approvedDate.HasValue)
                {
                    sheet.Cell(rowIndex, 1).Value = approvedDate.Value;
                    sheet.Cell(rowIndex, 1).Style.NumberFormat.Format = "dd/MM/yyyy";
                }
                else
                {
                    sheet.Cell(rowIndex, 1).Value = r.Date;
                }

                sheet.Cell(rowIndex, 2).Value = r.VoucherCode;
                sheet.Cell(rowIndex, 3).Value = supplier;
                sheet.Cell(rowIndex, 4).Value = r.InvoiceNumber ?? "";
                sheet.Cell(rowIndex, 5).Value = item.Name;
                sheet.Cell(rowIndex, 5).Style.Alignment.WrapText = true;
                sheet.Cell(rowIndex, 6).Value = sku;
                sheet.Cell(rowIndex, 7).Value = item.Unit;
                sheet.Cell(rowIndex, 8).Value = item.Qty;
                sheet.Cell(rowIndex, 8).Style.NumberFormat.Format = "#,##0.##";

                if (includePrices)
                {
                    var effectiveUnitPrice = item.KgPerUnit is > 0m
                        ? Math.Round(item.UnitPrice * item.KgPerUnit.Value, 2, MidpointRounding.AwayFromZero)
                        : item.UnitPrice;
                    sheet.Cell(rowIndex, 9).Value = effectiveUnitPrice;
                    sheet.Cell(rowIndex, 9).Style.NumberFormat.Format = "#,##0";

                    sheet.Cell(rowIndex, 10).FormulaA1 = $"=I{rowIndex}*H{rowIndex}";
                    sheet.Cell(rowIndex, 10).Style.NumberFormat.Format = "#,##0";

                    sheet.Cell(rowIndex, 11).Value = projectOrWarehouse;
                }
                else
                {
                    sheet.Cell(rowIndex, 9).Value = projectOrWarehouse;
                }

                for (var col = 1; col <= headers.Length; col++)
                    sheet.Cell(rowIndex, col).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;

                rowIndex++;
            }
        }

        var lastRow = Math.Max(1, rowIndex - 1);
        sheet.Range(1, 1, lastRow, headers.Length).SetAutoFilter();
        sheet.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public byte[] BuildExportWorkbook(IReadOnlyList<ExportDto> rows) =>
        BuildWorkbook(
            "Phieu xuat",
            ["Mã chứng từ", "Ngày", "Kho dự án", "Khách hàng", "Mã đơn hàng", "Trạng thái", "Người tạo", "Người duyệt", "Ghi chú"],
            rows.Select(r => new object?[]
            {
                r.VoucherCode,
                r.Date,
                r.Project ?? "",
                r.Customer,
                r.SoCode,
                r.Status,
                r.CreatedBy,
                r.ApprovedBy ?? "",
                r.Note,
            }));

    public byte[] BuildSingleExportWorkbook(ExportDto voucher)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Phieu xuat kho");

        sheet.Cell(1, 1).Value = "CÔNG TY TNHH ĐẦU TƯ PHÁT TRIỂN KỸ THUẬT CÔNG NGHỆ NAM VIỆT";
        sheet.Range(1, 1, 1, 6).Merge().Style.Font.Bold = true;

        sheet.Cell(2, 1).Value = "PHIẾU XUẤT KHO";
        var titleRange = sheet.Range(2, 1, 2, 6).Merge();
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
            ("Người duyệt", voucher.ApprovedBy ?? ""),
            ("Ngày", voucher.Date),
            ("Ghi chú", voucher.Note),
        };

        var rowIndex = 4;
        foreach (var (label, value) in metadata)
        {
            sheet.Cell(rowIndex, 1).Value = label;
            sheet.Cell(rowIndex, 1).Style.Font.Bold = true;
            sheet.Cell(rowIndex, 2).Value = value;
            sheet.Range(rowIndex, 2, rowIndex, 6).Merge();
            rowIndex++;
        }

        rowIndex++;
        var headers = new[] { "STT", "Mã VT", "Tên vật tư", "ĐVT", "SL", "Ghi chú" };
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
            sheet.Cell(rowIndex, 6).Value = item.Notes ?? "";
            sheet.Cell(rowIndex, 6).Style.Alignment.WrapText = true;

            for (var col = 1; col <= 6; col++)
                sheet.Cell(rowIndex, col).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;

            rowIndex++;
        }

        sheet.Cell(rowIndex, 1).Value = "Tổng cộng";
        sheet.Range(rowIndex, 1, rowIndex, 4).Merge().Style.Font.Bold = true;
        sheet.Cell(rowIndex, 5).Value = totalQty;
        sheet.Cell(rowIndex, 5).Style.Font.Bold = true;
        sheet.Cell(rowIndex, 5).Style.NumberFormat.Format = "#,##0.##";
        sheet.Cell(rowIndex, 6).Value = "";
        for (var col = 1; col <= 6; col++)
            sheet.Cell(rowIndex, col).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;

        rowIndex += 2;
        var sigRow = rowIndex;
        var signatures = new (int StartCol, int EndCol, string Label)[]
        {
            (1, 2, "Người lập phiếu"),
            (3, 4, "Thủ kho (xuất/nhận) / Chỉ huy công trình"),
            (5, 6, "Trưởng bộ phận"),
        };
        foreach (var (startCol, endCol, label) in signatures)
        {
            sheet.Cell(sigRow, startCol).Value = label;
            var sigRange = sheet.Range(sigRow, startCol, sigRow, endCol).Merge();
            sigRange.Style.Font.Bold = true;
            sigRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            sigRange.Style.Alignment.WrapText = true;

            sheet.Cell(sigRow + 1, startCol).Value = "(Ký, ghi rõ họ tên)";
            var hintRange = sheet.Range(sigRow + 1, startCol, sigRow + 1, endCol).Merge();
            hintRange.Style.Font.Italic = true;
            hintRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        sheet.Cell(sigRow + 4, 1).Value = voucher.CreatedBy?.Trim() ?? "";
        var creatorSigRange = sheet.Range(sigRow + 4, 1, sigRow + 4, 2).Merge();
        creatorSigRange.Style.Font.Bold = true;
        creatorSigRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        sheet.Columns().AdjustToContents();
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    public byte[] BuildTransferWorkbook(IReadOnlyList<TransferDto> rows) =>
        BuildWorkbook(
            "Phieu chuyen",
            ["Mã chứng từ", "Ngày", "Kho nguồn", "Kho đích", "Dự án nguồn", "Dự án đích", "Mục đích xuất", "Trạng thái", "Người tạo", "Người duyệt", "Ghi chú"],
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
                r.ApprovedBy ?? "",
                r.Note,
            }));

    private static DateTime? ResolveApprovedVietnamDate(string? approvedAtIso, string? fallbackDateStr)
    {
        if (!string.IsNullOrWhiteSpace(approvedAtIso)
            && DateTime.TryParse(approvedAtIso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt))
        {
            var utc = dt.Kind switch
            {
                DateTimeKind.Utc => dt,
                DateTimeKind.Local => dt.ToUniversalTime(),
                _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc),
            };
            return TimeZoneInfo.ConvertTimeFromUtc(utc, VietnamClock.TimeZone).Date;
        }

        if (!string.IsNullOrWhiteSpace(fallbackDateStr))
        {
            if (DateOnly.TryParseExact(fallbackDateStr.Trim(), "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return d.ToDateTime(TimeOnly.MinValue);
            if (DateOnly.TryParse(fallbackDateStr.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
                return d.ToDateTime(TimeOnly.MinValue);
        }

        return null;
    }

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
