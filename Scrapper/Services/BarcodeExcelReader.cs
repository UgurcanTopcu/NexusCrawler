using OfficeOpenXml;

namespace Scrapper.Services;

/// <summary>
/// Reads the barcode list out of an uploaded workbook.
///
/// Shared by the barcode existence check and the barcode product scrape, which
/// both expect the same input shape: barcodes in column A of the first sheet.
/// </summary>
public static class BarcodeExcelReader
{
    private static readonly string[] HeaderValues = { "barcode", "barkod", "ean", "upc", "gtin" };

    /// <summary>
    /// First worksheet, column A. Skips a header row, splits multi-barcode cells
    /// on '|', strips spaces and dashes, and drops anything under 10 characters.
    /// </summary>
    /// <remarks>
    /// Exceptions are deliberately not swallowed here - a workbook that cannot be
    /// opened should surface to the caller rather than look like an empty file.
    /// </remarks>
    public static List<string> ReadBarcodes(Stream excelStream)
    {
        var barcodes = new List<string>();

        using var package = new ExcelPackage(excelStream);
        var worksheet = package.Workbook.Worksheets.FirstOrDefault();

        if (worksheet == null)
            return barcodes;

        var rowCount = worksheet.Dimension?.Rows ?? 0;
        int startRow = 1;
        var firstCell = worksheet.Cells[1, 1].Value?.ToString()?.Trim()?.ToLower() ?? "";
        if (HeaderValues.Contains(firstCell))
            startRow = 2;

        for (int row = startRow; row <= rowCount; row++)
        {
            var cellValue = worksheet.Cells[row, 1].Value?.ToString()?.Trim();

            if (string.IsNullOrWhiteSpace(cellValue))
                continue;

            var individualBarcodes = cellValue.Split('|', StringSplitOptions.RemoveEmptyEntries);

            foreach (var barcode in individualBarcodes)
            {
                var cleanBarcode = barcode.Trim().Replace(" ", "").Replace("-", "");

                // Skip barcodes with less than 10 characters (invalid/incomplete barcodes)
                if (!string.IsNullOrWhiteSpace(cleanBarcode) && cleanBarcode.Length >= 10)
                    barcodes.Add(cleanBarcode);
            }
        }

        return barcodes;
    }
}
