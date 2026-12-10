using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Ascendra.Agents.Domain;
using ExcelDataReader;

namespace Ascendra.Agents.Infrastructure;

/// <summary>Lee la cartera de asignación sin conservar el archivo en el servidor.</summary>
public sealed class AssignmentWorkbookReader
{
    private static readonly IReadOnlyDictionary<string, string> RequiredColumns = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["cliente_unico"] = "CLIENTE_UNICO",
        ["nombre_cte"] = "NOMBRE_CTE",
        ["dique"] = "DIQUE",
        ["producto"] = "PRODUCTO",
        ["saldo_total"] = "SALDO_TOTAL"
    };

    public async Task<AssignmentWorkbook> ReadAsync(Stream source, string fileName,
        CancellationToken cancellationToken = default)
    {
        await using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, cancellationToken);
        var data = buffer.ToArray();
        var fingerprint = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var stream = new MemoryStream(data, writable: false);
        using var reader = ExcelReaderFactory.CreateReader(stream);
        if (!reader.Read()) throw new InvalidDataException("El Excel no contiene encabezados.");

        var columns = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < reader.FieldCount; index++)
        {
            var key = Header(reader.GetValue(index));
            if (!string.IsNullOrWhiteSpace(key) && !columns.ContainsKey(key)) columns[key] = index;
        }
        var missing = RequiredColumns.Where(required => !columns.ContainsKey(required.Key)).Select(required => required.Value).ToArray();
        if (missing.Length > 0)
            throw new InvalidDataException($"Faltan las columnas obligatorias: {string.Join(", ", missing)}.");

        var rows = new List<AssignmentPortfolioRow>();
        var sourceRow = 1;
        while (reader.Read())
        {
            sourceRow++;
            var values = RequiredColumns.Keys.Select(key => reader.GetValue(columns[key])).ToArray();
            if (values.All(IsEmpty)) continue;
            var client = ClientId(values[0]);
            if (string.IsNullOrWhiteSpace(client))
                throw new InvalidDataException($"La fila {sourceRow:N0} no contiene CLIENTE_UNICO.");
            rows.Add(new AssignmentPortfolioRow(client, Text(values[3]), Decimal(values[4]), Dique(values[2]), sourceRow, Text(values[1])));
        }
        if (rows.Count == 0) throw new InvalidDataException("El Excel no contiene cuentas para asignar.");
        var duplicates = rows.GroupBy(row => row.ClientId, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Take(5).Select(group => group.Key).ToArray();
        if (duplicates.Length > 0)
            throw new InvalidDataException($"CLIENTE_UNICO está repetido: {string.Join(", ", duplicates)}.");
        return new AssignmentWorkbook(Path.GetFileName(fileName), reader.Name, fingerprint, rows);
    }

    private static string Header(object? value) => Regex.Replace(
        IdentityNormalization.Normalize(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty), "[^a-z0-9]+", "_")
        .Trim('_');

    private static bool IsEmpty(object? value) => value is null or DBNull || (value is string text && string.IsNullOrWhiteSpace(text));
    private static string? Text(object? value) => IsEmpty(value) ? null : Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
    private static string ClientId(object? value)
    {
        if (IsEmpty(value)) return string.Empty;
        if (value is double numeric && Math.Abs(numeric % 1d) < double.Epsilon)
            return numeric.ToString("0", CultureInfo.InvariantCulture);
        if (value is decimal decimalValue && decimal.Truncate(decimalValue) == decimalValue)
            return decimalValue.ToString("0", CultureInfo.InvariantCulture);
        return (Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).Trim().ToUpperInvariant();
    }
    private static decimal? Decimal(object? value)
    {
        if (IsEmpty(value)) return null;
        if (value is decimal decimalValue) return decimalValue;
        if (value is double doubleValue) return Convert.ToDecimal(doubleValue, CultureInfo.InvariantCulture);
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        return decimal.TryParse(text.Replace("$", string.Empty).Replace(",", string.Empty), NumberStyles.Number | NumberStyles.AllowCurrencySymbol,
            CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }
    private static string? Dique(object? value)
    {
        var decimalValue = Decimal(value);
        if (decimalValue is not null) return decimalValue.Value.ToString("0.##", CultureInfo.InvariantCulture);
        return Text(value);
    }
}

public sealed record AssignmentWorkbook(string FileName, string SheetName, string Fingerprint,
    IReadOnlyList<AssignmentPortfolioRow> Rows);
