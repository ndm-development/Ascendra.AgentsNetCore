using Ascendra.Agents.Web.Infrastructure;
using Ascendra.Agents.Web.Domain;
using Npgsql;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Agrega teléfonos capturados por los agentes a la libreta acumulativa. La
/// escritura se valida y se confirma en PostgreSQL antes de recalcular el
/// corte, por lo que no depende de que el navegador conserve un estado actual.
/// </summary>
public sealed class ReferenceContactService(
    PostgresDatabase database,
    ExcelSnapshotStore snapshots)
{
    public static readonly IReadOnlyList<string> Relationships =
        ["Titular", "Padre", "Madre", "Hermano", "Vecino", "Pareja", "Tio", "Compañero de trabajo", "Jefe"];

    public async Task AddAsync(string? clientId, string? phone, string? relationship, string? agentId,
        CancellationToken cancellationToken = default)
    {
        var normalizedClientId = clientId?.Trim() ?? string.Empty;
        var normalizedPhone = TextNormalization.Phone(phone);
        var normalizedRelationship = Relationships.FirstOrDefault(candidate =>
            candidate.Equals(relationship?.Trim(), StringComparison.OrdinalIgnoreCase));
        var normalizedAgentId = agentId?.Trim() ?? string.Empty;

        if (normalizedClientId.Length == 0) throw new InvalidOperationException("Selecciona un CLIENTE_UNICO válido.");
        if (normalizedPhone.Length != 10) throw new InvalidOperationException("El número telefónico debe tener 10 dígitos.");
        if (normalizedRelationship is null) throw new InvalidOperationException("Selecciona un parentesco válido.");
        if (normalizedAgentId.Length == 0) throw new InvalidOperationException("No se identificó al agente que registra la referencia.");

        try
        {
            await using var connection = await database.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var lockCommand = new NpgsqlCommand(
                "SET LOCAL lock_timeout = '5s'; SELECT pg_advisory_xact_lock(831731, 2);",
                connection, transaction))
            {
                await lockCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var client = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM crm_clientes_operativos
                    WHERE upper(btrim(cliente_unico)) = upper(btrim(@client))
                );
                """, connection, transaction))
            {
                client.Parameters.AddWithValue("client", normalizedClientId);
                if (await client.ExecuteScalarAsync(cancellationToken) is not true)
                    throw new InvalidOperationException("El CLIENTE_UNICO no está disponible en el corte actual.");
            }

            string? storedManualRelationship;
            await using (var manual = new NpgsqlCommand("""
                SELECT parentesco
                FROM crm_referencias_manuales
                WHERE upper(btrim(cliente_unico)) = upper(btrim(@client)) AND telefono = @phone
                ORDER BY _id DESC
                LIMIT 1;
                """, connection, transaction))
            {
                manual.Parameters.AddWithValue("client", normalizedClientId);
                manual.Parameters.AddWithValue("phone", normalizedPhone);
                storedManualRelationship = await manual.ExecuteScalarAsync(cancellationToken) as string;
            }

            // Si una petición anterior alcanzó a confirmar la tabla manual pero
            // falló antes de actualizar la vista operativa, la siguiente visita
            // debe reparar y mostrar el contacto, no reportarlo como duplicado.
            if (!string.IsNullOrWhiteSpace(storedManualRelationship))
            {
                await UpsertOperationalContactAsync(connection, transaction,
                    normalizedClientId, normalizedPhone, storedManualRelationship, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                snapshots.AppendReference(normalizedClientId, normalizedPhone, storedManualRelationship);
                return;
            }

            await using (var duplicate = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM crm_contactos_operativos
                    WHERE upper(btrim(cliente_unico)) = upper(btrim(@client)) AND telefono = @phone
                );
                """, connection, transaction))
            {
                duplicate.Parameters.AddWithValue("client", normalizedClientId);
                duplicate.Parameters.AddWithValue("phone", normalizedPhone);
                if (await duplicate.ExecuteScalarAsync(cancellationToken) is true)
                    throw new InvalidOperationException("Ese número ya está relacionado con este CLIENTE_UNICO.");
            }

            await using (var insert = new NpgsqlCommand("""
                INSERT INTO crm_referencias_manuales (cliente_unico, telefono, parentesco, agregado_por)
                VALUES (@client, @phone, @relationship, @agent);
                """, connection, transaction))
            {
                insert.Parameters.AddWithValue("client", normalizedClientId);
                insert.Parameters.AddWithValue("phone", normalizedPhone);
                insert.Parameters.AddWithValue("relationship", normalizedRelationship);
                insert.Parameters.AddWithValue("agent", normalizedAgentId);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            // Mantiene disponible el contacto en el corte actual sin lanzar
            // un recálculo de pagos y promesas. El proceso nocturno volverá a
            // reconstruir esta fila desde crm_referencias_manuales.
            await UpsertOperationalContactAsync(connection, transaction,
                normalizedClientId, normalizedPhone, normalizedRelationship, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == "23505")
        {
            throw new InvalidOperationException("Ese número ya está relacionado con este CLIENTE_UNICO.", exception);
        }
        snapshots.AppendReference(normalizedClientId, normalizedPhone, normalizedRelationship);
    }

    public async Task<IReadOnlyList<ContactRecord>> FindPersistedByPhoneAsync(
        string? phone, CancellationToken cancellationToken = default)
    {
        var normalizedPhone = OperationalProcessingRules.Phone(phone);
        if (normalizedPhone.Length != 10) return [];

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        return await FindPersistedByPhoneAsync(connection, normalizedPhone, cancellationToken);
    }

    internal static async Task<IReadOnlyList<ContactRecord>> FindPersistedByPhoneAsync(
        NpgsqlConnection connection, string normalizedPhone, CancellationToken cancellationToken)
    {
        if (normalizedPhone.Length != 10) return [];
        await using var command = new NpgsqlCommand("""
            SELECT cliente_unico, telefono, referencia, parentesco, nombre_cliente,
                   producto, saldo_total, estatus, origen
            FROM (
                SELECT contacto.cliente_unico, contacto.telefono,
                       COALESCE(contacto.nombre_referencia, '') AS referencia,
                       COALESCE(contacto.parentesco, '') AS parentesco,
                       COALESCE(cliente.nombre_cliente_ultimo, '') AS nombre_cliente,
                       COALESCE(cliente.producto_ultimo, '') AS producto,
                       cliente.saldo_total_ultimo AS saldo_total,
                       CASE WHEN cliente.activo THEN 'Activo' ELSE 'Inactivo' END AS estatus,
                       COALESCE(contacto.origen, 'Referencia') AS origen
                FROM crm_contactos_operativos contacto
                LEFT JOIN crm_clientes_operativos cliente
                    ON upper(btrim(cliente.cliente_unico)) = upper(btrim(contacto.cliente_unico))
                WHERE contacto.telefono = @phone

                UNION

                SELECT referencia.cliente_unico, referencia.telefono,
                       '' AS referencia, referencia.parentesco,
                       COALESCE(cliente.nombre_cliente_ultimo, '') AS nombre_cliente,
                       COALESCE(cliente.producto_ultimo, '') AS producto,
                       cliente.saldo_total_ultimo AS saldo_total,
                       CASE WHEN cliente.activo THEN 'Activo' ELSE 'Inactivo' END AS estatus,
                       'Referencia' AS origen
                FROM crm_referencias_manuales referencia
                LEFT JOIN crm_clientes_operativos cliente
                    ON upper(btrim(cliente.cliente_unico)) = upper(btrim(referencia.cliente_unico))
                WHERE referencia.telefono = @phone
            ) contactos
            ORDER BY cliente_unico, telefono, referencia, parentesco, origen;
            """, connection);
        command.Parameters.AddWithValue("phone", normalizedPhone);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var contacts = new List<ContactRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            contacts.Add(new ContactRecord(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                reader.GetString(7), reader.GetString(8)));
        }
        return ClientPhones.Unique(contacts);
    }

    private static async Task UpsertOperationalContactAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string clientId, string phone, string relationship,
        CancellationToken cancellationToken)
    {
        await using var operationalContact = new NpgsqlCommand("""
            INSERT INTO crm_contactos_operativos (
                clave_contacto, cliente_unico, telefono, nombre_referencia,
                parentesco, origen, primera_ejecucion, ultima_ejecucion,
                primera_visto_en, ultimo_visto_en)
            SELECT concat_ws(E'\\x1f', @client, @phone, '', @relationship, 'Referencia'),
                   @client, @phone, '', @relationship, 'Referencia',
                   actual.id_ejecucion, actual.id_ejecucion, now(), now()
            FROM crm_proceso_actual actual
            WHERE actual.id=true AND NOT EXISTS (
                SELECT 1 FROM crm_contactos_operativos
                WHERE upper(btrim(cliente_unico)) = upper(btrim(@client)) AND telefono = @phone
            )
            ON CONFLICT (clave_contacto) DO UPDATE SET
                ultima_ejecucion=excluded.ultima_ejecucion,
                ultimo_visto_en=excluded.ultimo_visto_en;
            """, connection, transaction);
        operationalContact.Parameters.AddWithValue("client", clientId);
        operationalContact.Parameters.AddWithValue("phone", phone);
        operationalContact.Parameters.AddWithValue("relationship", relationship);
        await operationalContact.ExecuteNonQueryAsync(cancellationToken);
    }
}
