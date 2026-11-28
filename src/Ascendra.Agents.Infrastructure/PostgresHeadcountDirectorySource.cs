using Npgsql;

namespace Ascendra.Agents.Infrastructure;

/// <summary>Fuente del padrón publicado por el importador, sin volver a abrir headcount.xlsx en el CRM.</summary>
public interface IHeadcountDirectorySource
{
    Task<HeadcountImport> ReadAsync(CancellationToken cancellationToken = default);
}

public sealed class PostgresHeadcountDirectorySource(PostgresDatabase database) : IHeadcountDirectorySource
{
    private const string Dataset = "headcount_fuente";

    public async Task<HeadcountImport> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        var fingerprint = await ReadFingerprintAsync(connection, cancellationToken);
        var rows = new List<WorkbookRow>();
        IReadOnlySet<string>? headers = null;
        await using var command = new NpgsqlCommand("SELECT * FROM crm_headcount_fuente_vigentes ORDER BY _fila_origen;", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var index = 0; index < reader.FieldCount; index++)
            {
                var header = TextNormalization.Header(reader.GetName(index));
                values[header] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            }
            headers ??= values.Keys.ToHashSet(StringComparer.Ordinal);
            rows.Add(new WorkbookRow(values));
        }

        // Las columnas siguen disponibles aunque el lote publicado no tenga filas.
        headers ??= Enumerable.Range(0, reader.FieldCount)
            .Select(index => TextNormalization.Header(reader.GetName(index)))
            .ToHashSet(StringComparer.Ordinal);
        return HeadcountDirectoryMapper.Map(new WorkbookTable(rows, headers), fingerprint, "el lote vigente de headcount");
    }

    private static async Task<string> ReadFingerprintAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT sha256
            FROM crm_import_lotes
            WHERE conjunto = @dataset AND clave_origen = @dataset AND vigente IS TRUE
            ORDER BY cargado_en DESC
            LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("dataset", Dataset);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        if (result is not string fingerprint || string.IsNullOrWhiteSpace(fingerprint))
            throw new InvalidOperationException("No existe un lote vigente de headcount en PostgreSQL para inicializar el padrón.");
        return fingerprint;
    }
}
