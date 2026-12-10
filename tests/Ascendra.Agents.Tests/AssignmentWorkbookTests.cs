using Ascendra.Agents.Infrastructure;
using ClosedXML.Excel;

namespace Ascendra.Agents.Tests;

public sealed class AssignmentWorkbookTests
{
    [Fact]
    public async Task ReaderImportsSaldoTotalFromTheAssignmentLayout()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ascendra-assignment-{Guid.NewGuid():N}.xlsx");
        try
        {
            using (var workbook = new XLWorkbook())
            {
                var sheet = workbook.AddWorksheet("Cartera");
                string[] headers = ["CLIENTE_UNICO", "NOMBRE_CTE", "DIQUE", "PRODUCTO", "SALDO_TOTAL"];
                for (var column = 0; column < headers.Length; column++) sheet.Cell(1, column + 1).Value = headers[column];
                sheet.Cell(2, 1).Value = "1-1-001";
                sheet.Cell(2, 2).Value = "CLIENTE DE PRUEBA";
                sheet.Cell(2, 3).Value = "0 a 13";
                sheet.Cell(2, 4).Value = "CONSUMO";
                sheet.Cell(2, 5).Value = 1234.56m;
                workbook.SaveAs(path);
            }

            await using var stream = File.OpenRead(path);
            var result = await new AssignmentWorkbookReader().ReadAsync(stream, Path.GetFileName(path));

            var row = Assert.Single(result.Rows);
            Assert.Equal("1-1-001", row.ClientId);
            Assert.Equal(1234.56m, row.Balance);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
