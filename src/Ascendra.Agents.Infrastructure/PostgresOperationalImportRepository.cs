using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace Ascendra.Agents.Infrastructure;

/// <summary>Carga transaccional de fuentes. No actualiza promesas, roles ni datos operativos existentes.</summary>
public sealed class PostgresOperationalImportRepository : IOperationalImportRepository
{
    private readonly NpgsqlDataSource? _dataSource;
    private readonly PostgresDatabase? _database;
    private readonly bool _allowSchemaChanges;

    // El importador de consola prepara fuentes nuevas; la pantalla web sólo
    // publica datos sobre el esquema previamente aprovisionado.
    public PostgresOperationalImportRepository(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
        _allowSchemaChanges = true;
    }

    public PostgresOperationalImportRepository(PostgresDatabase database) => _database = database;

    public async Task<DataImportResult> ImportAsync(DataImportBatch batch, CancellationToken cancellationToken = default)
    {
        var table = OperationalDatasets.Table(batch.Dataset);
        if (batch.Columns.Count == 0 || batch.Columns.Select(column => column.Name).Distinct().Count() != batch.Columns.Count
            || batch.Columns.Any(column => !Regex.IsMatch(column.Name, "^[a-z][a-z0-9_]{0,54}$")))
            throw new InvalidOperationException("Los encabezados no son válidos para la importación.");
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        async Task Execute(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction) { CommandTimeout = 120 };
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await Execute("SET LOCAL lock_timeout = '5s'; SELECT pg_advisory_xact_lock(831731, 2);");
        if (!await RelationExistsAsync(connection, transaction, "crm_import_lotes", cancellationToken))
        {
            RequireSchemaChanges();
            await Execute(OperationalImportSchema.Sql);
        }
        var lotColumns = await ExistingColumnsAsync(connection, transaction, "crm_import_lotes", cancellationToken);
        if (!lotColumns.Contains("cargado_por"))
        {
            RequireSchemaChanges();
            await Execute("ALTER TABLE crm_import_lotes ADD COLUMN cargado_por text NULL;");
        }
        if (!await RelationExistsAsync(connection, transaction, table, cancellationToken))
        {
            RequireSchemaChanges();
            await Execute($"""
                CREATE TABLE IF NOT EXISTS public.{Quote(table)} (
                    _id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    _lote_id uuid NULL REFERENCES crm_import_lotes(id_lote),
                    _fila_origen integer NULL,
                    _incidencias jsonb NULL,
                    UNIQUE (_lote_id, _fila_origen)
                );
                """);
        }
        var existingColumns = await ExistingColumnsAsync(connection, transaction, table, cancellationToken);
        var missingColumns = batch.Columns.Where(column => !existingColumns.Contains(column.Name)).ToArray();
        if (missingColumns.Length > 0)
        {
            RequireSchemaChanges();
            await Execute(string.Join('\n', missingColumns.Select(column =>
                $"ALTER TABLE public.{Quote(table)} ADD COLUMN {Quote(column.Name)} {SqlType(column.Type)} NULL;")));
        }
        await ValidateSchemaAsync(connection, transaction, table, batch.Columns, cancellationToken);
        if (_allowSchemaChanges)
            await EnsureClientIndexAsync(connection, transaction, table, batch.Columns, Execute, cancellationToken);
        var viewColumns = await ExistingColumnsAsync(connection, transaction, table + "_vigentes", cancellationToken);
        if (viewColumns.Count == 0 || batch.Columns.Any(column => !viewColumns.Contains(column.Name)))
        {
            RequireSchemaChanges();
            await Execute($"""
                CREATE OR REPLACE VIEW public.{Quote(table + "_vigentes")} AS
                SELECT lote.archivo_origen AS _archivo_origen, lote.hoja_origen AS _hoja_origen,
                    lote.cargado_en AS _cargado_en, fila.*
                FROM public.{Quote(table)} fila JOIN crm_import_lotes lote ON fila._lote_id = lote.id_lote
                WHERE lote.vigente IS TRUE;
                """);
        }

        Guid? existingId = null;
        var current = false;
        await using (var existing = new NpgsqlCommand("""
            SELECT id_lote, vigente FROM crm_import_lotes
            WHERE conjunto=@dataset AND clave_origen=@source AND sha256=@hash AND version_lector=1;
            """, connection, transaction))
        {
            existing.Parameters.AddWithValue("dataset", batch.Dataset);
            existing.Parameters.AddWithValue("source", batch.SourceKey);
            existing.Parameters.AddWithValue("hash", batch.Fingerprint);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) { existingId = reader.GetGuid(0); current = !reader.IsDBNull(1) && reader.GetBoolean(1); }
        }
        if (existingId is not null)
        {
            await VerifyAsync(connection, transaction, table, existingId.Value, batch, cancellationToken);
            var existingAffectedClientIds = batch.Dataset is "pagos" or "referencias"
                ? await ClientIdsForSourceAsync(connection, transaction, table, batch, cancellationToken)
                : null;
            await transaction.CommitAsync(cancellationToken);
            return new(batch.Dataset, batch.SourceKey, batch.Rows.Count, Imported: false, Current: current,
                AffectedClientIds: existingAffectedClientIds);
        }
        var appendOnly = batch.Dataset == "referencias";
        var replacesCurrent = false;
        await using (var currentSource = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM crm_import_lotes
                WHERE conjunto=@dataset AND clave_origen=@source AND vigente IS TRUE
            );
            """, connection, transaction))
        {
            currentSource.Parameters.AddWithValue("dataset", batch.Dataset);
            currentSource.Parameters.AddWithValue("source", batch.SourceKey);
            replacesCurrent = !appendOnly && await currentSource.ExecuteScalarAsync(cancellationToken) is true;
        }
        var id = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO crm_import_lotes
                (id_lote, conjunto, clave_origen, archivo_origen, hoja_origen, sha256, version_lector, filas, columnas, vigente, cargado_en, cargado_por)
            VALUES (@id, @dataset, @source, @file, @sheet, @hash, 1, @rows, @columns, @vigente, now(), @uploadedBy);
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("dataset", batch.Dataset);
            insert.Parameters.AddWithValue("source", batch.SourceKey);
            insert.Parameters.AddWithValue("file", batch.FileName);
            insert.Parameters.AddWithValue("sheet", batch.SheetName);
            insert.Parameters.AddWithValue("hash", batch.Fingerprint);
            insert.Parameters.AddWithValue("rows", batch.Rows.Count);
            insert.Parameters.AddWithValue("columns", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(batch.Columns));
            insert.Parameters.AddWithValue("vigente", appendOnly);
            insert.Parameters.AddWithValue("uploadedBy", NpgsqlDbType.Text,
                batch.UploadedBy is null ? DBNull.Value : batch.UploadedBy);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        var names = string.Join(", ", batch.Columns.Select(column => Quote(column.Name)));
        await using (var copy = await connection.BeginBinaryImportAsync(
            $"COPY public.{Quote(table)} (_lote_id, _fila_origen, _incidencias, {names}) FROM STDIN (FORMAT BINARY)", cancellationToken))
        {
            foreach (var row in batch.Rows)
            {
                await copy.StartRowAsync(cancellationToken);
                await copy.WriteAsync(id, NpgsqlDbType.Uuid, cancellationToken);
                await copy.WriteAsync(row.SourceRow, NpgsqlDbType.Integer, cancellationToken);
                if (row.Issues is null) await copy.WriteNullAsync(cancellationToken);
                else await copy.WriteAsync(row.Issues, NpgsqlDbType.Jsonb, cancellationToken);
                for (var index = 0; index < batch.Columns.Count; index++)
                {
                    var value = row.Values[index];
                    if (value is null) await copy.WriteNullAsync(cancellationToken);
                    else await copy.WriteAsync(value, DbType(batch.Columns[index].Type), cancellationToken);
                }
            }
            await copy.CompleteAsync(cancellationToken);
        }
        await CanonicalizeImportedAgentNamesAsync(connection, transaction, table, id, batch.Columns, cancellationToken);
        await VerifyAsync(connection, transaction, table, id, batch, cancellationToken);
        // Al sustituir una semana, el recálculo dirigido debe abarcar también
        // clientes que estaban en la versión anterior y ya no vienen en el
        // Excel. Conservamos el alcance de todas las versiones de esta fuente
        // para que un reintento tras un fallo de publicación siga siendo seguro.
        var affectedClientIds = batch.Dataset is "pagos" or "referencias"
            ? await ClientIdsForSourceAsync(connection, transaction, table, batch, cancellationToken)
            : null;
        await using (var publish = new NpgsqlCommand(appendOnly ? """
            UPDATE crm_import_lotes SET vigente=true WHERE id_lote=@id;
            """ : """
            UPDATE crm_import_lotes SET vigente=false WHERE conjunto=@dataset AND clave_origen=@source AND vigente IS TRUE;
            UPDATE crm_import_lotes SET vigente=true WHERE id_lote=@id;
            """, connection, transaction))
        {
            publish.Parameters.AddWithValue("dataset", batch.Dataset);
            publish.Parameters.AddWithValue("source", batch.SourceKey);
            publish.Parameters.AddWithValue("id", id);
            await publish.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(batch.Dataset, batch.SourceKey, batch.Rows.Count, Imported: true, Current: true,
            replacesCurrent, affectedClientIds);
    }

    private void RequireSchemaChanges()
    {
        if (!_allowSchemaChanges)
            throw new InvalidOperationException("El archivo no coincide con las columnas habilitadas para esta carga. No se modificó el esquema ni el lote vigente; revisa el formato del archivo.");
    }

    private static async Task<IReadOnlyList<string>> ClientIdsForSourceAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string table, DataImportBatch batch, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT DISTINCT upper(btrim(coalesce(fila.cliente_unico::text, '')))
            FROM public.{Quote(table)} fila
            JOIN crm_import_lotes lote ON lote.id_lote=fila._lote_id
            WHERE lote.conjunto=@dataset AND lote.clave_origen=@source
              AND btrim(coalesce(fila.cliente_unico::text, '')) <> ''
            ORDER BY 1;
            """, connection, transaction);
        command.Parameters.AddWithValue("dataset", batch.Dataset);
        command.Parameters.AddWithValue("source", batch.SourceKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var clients = new List<string>();
        while (await reader.ReadAsync(cancellationToken)) clients.Add(reader.GetString(0));
        return clients;
    }

    private static async Task VerifyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string table,
        Guid id, DataImportBatch batch, CancellationToken cancellationToken)
    {
        var amountIndex = batch.Columns.ToList().FindIndex(column => column.Name == "recuperacion_por_gestion");
        var amountSql = amountIndex >= 0 ? ", COALESCE(SUM(recuperacion_por_gestion), 0)" : string.Empty;
        await using var command = new NpgsqlCommand($"SELECT COUNT(*){amountSql} FROM public.{Quote(table)} WHERE _lote_id=@id;", connection, transaction);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (reader.GetInt64(0) != batch.Rows.Count) throw new InvalidOperationException("La cantidad persistida no coincide con el archivo.");
        if (amountIndex >= 0 && reader.GetDecimal(1) != batch.Rows.Sum(row => row.Values[amountIndex] as decimal? ?? 0m))
            throw new InvalidOperationException("El total de recuperación no coincide con el archivo.");
    }

    /// <summary>
    /// Conserva el lote, pero lleva los campos de agente a la identidad del
    /// padrón. Así una importación posterior no revive abreviaturas ni cambia
    /// la etiqueta de una misma persona.
    /// </summary>
    private static async Task CanonicalizeImportedAgentNamesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string table, Guid lotId, IReadOnlyList<ImportColumn> columns,
        CancellationToken cancellationToken)
    {
        var names = columns.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!names.Contains("agente")) return;

        await using (var available = new NpgsqlCommand("""
            SELECT to_regclass('public.crm_agentes_canonicos') IS NOT NULL
               AND to_regclass('public.crm_agentes_aliases_unicos') IS NOT NULL;
            """, connection, transaction))
        {
            if (await available.ExecuteScalarAsync(cancellationToken) is not true) return;
        }

        const string normalizedName = "translate(lower(regexp_replace(btrim(destino.\"agente\"), '\\s+', ' ', 'g')), 'áéíóúüñ', 'aeiouun')";
        bool hasAgentId;
        await using (var schema = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema='public' AND table_name=@table AND column_name='agente_id'
            );
            """, connection, transaction))
        {
            schema.Parameters.AddWithValue("table", table);
            hasAgentId = await schema.ExecuteScalarAsync(cancellationToken) is true;
        }

        var commandText = hasAgentId
            ? $"""
                WITH candidatos AS (
                    SELECT destino._id,
                           COALESCE(directo.agente_id, alias.agente_id) AS agente_id,
                           COALESCE(directo.agente, alias.agente) AS agente
                    FROM public.{Quote(table)} destino
                    LEFT JOIN crm_agentes_canonicos directo
                      ON lower(btrim(destino."agente_id"::text))=lower(directo.agente_id)
                    LEFT JOIN crm_agentes_aliases_unicos alias
                      ON alias.llave={normalizedName}
                    WHERE destino._lote_id=@lot
                )
                UPDATE public.{Quote(table)} destino
                SET "agente_id"=candidatos.agente_id, "agente"=candidatos.agente
                FROM candidatos
                WHERE destino._id=candidatos._id
                  AND candidatos.agente_id IS NOT NULL
                  AND (destino."agente_id" IS DISTINCT FROM candidatos.agente_id
                    OR destino."agente" IS DISTINCT FROM candidatos.agente);
                """
            : $"""
                UPDATE public.{Quote(table)} destino
                SET "agente"=alias.agente
                FROM crm_agentes_aliases_unicos alias
                WHERE destino._lote_id=@lot
                  AND alias.llave={normalizedName}
                  AND destino."agente" IS DISTINCT FROM alias.agente;
                """;
        await using var command = new NpgsqlCommand(commandText, connection, transaction);
        command.Parameters.AddWithValue("lot", lotId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
        _dataSource is not null
            ? _dataSource.OpenConnectionAsync(cancellationToken).AsTask()
            : _database is not null
                ? _database.OpenConnectionAsync(cancellationToken)
                : throw new InvalidOperationException("Falta una conexión PostgreSQL para importar datos.");

    private static async Task ValidateSchemaAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string table, IReadOnlyList<ImportColumn> columns, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT column_name, data_type, is_nullable FROM information_schema.columns
            WHERE table_schema='public' AND table_name=@table;
            """, connection, transaction);
        command.Parameters.AddWithValue("table", table);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(0);
            var column = columns.FirstOrDefault(value => value.Name == name);
            if (name != "_id" && reader.GetString(2) != "YES")
                throw new InvalidOperationException($"La columna {table}.{name} no admite nulos.");
            if (column is not null && reader.GetString(1) != SqlType(column.Type))
                throw new InvalidOperationException($"El tipo de {table}.{name} cambió respecto a la importación anterior.");
        }
    }

    private static async Task<HashSet<string>> ExistingColumnsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT column_name FROM information_schema.columns
            WHERE table_schema='public' AND table_name=@table;
            """, connection, transaction);
        command.Parameters.AddWithValue("table", table);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken)) columns.Add(reader.GetString(0));
        return columns;
    }

    private static async Task<bool> RelationExistsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string relation, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT to_regclass(@relation) IS NOT NULL;", connection, transaction);
        command.Parameters.AddWithValue("relation", $"public.{relation}");
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task EnsureClientIndexAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string table, IReadOnlyList<ImportColumn> columns, Func<string, Task> execute,
        CancellationToken cancellationToken)
    {
        if (!columns.Any(column => column.Name == "cliente_unico") || table is not "crm_pagos" and not "crm_cartera")
            return;
        var index = table == "crm_pagos"
            ? "ix_crm_pagos_cliente_unico_normalizado"
            : "ix_crm_cartera_cliente_unico_normalizado";
        await using var exists = new NpgsqlCommand("SELECT to_regclass(@index) IS NOT NULL;", connection, transaction);
        exists.Parameters.AddWithValue("index", $"public.{index}");
        if (await exists.ExecuteScalarAsync(cancellationToken) is true) return;
        await execute($"CREATE INDEX {index} ON public.{Quote(table)} (upper(btrim(coalesce(cliente_unico, ''))));");
    }

    private static string Quote(string name) => '"' + name + '"';
    private static string SqlType(ImportValueType type) => type switch
    {
        ImportValueType.Integer => "integer", ImportValueType.Decimal => "numeric",
        ImportValueType.Timestamp => "timestamp without time zone", _ => "text"
    };
    private static NpgsqlDbType DbType(ImportValueType type) => type switch
    {
        ImportValueType.Integer => NpgsqlDbType.Integer, ImportValueType.Decimal => NpgsqlDbType.Numeric,
        ImportValueType.Timestamp => NpgsqlDbType.Timestamp, _ => NpgsqlDbType.Text
    };
}
