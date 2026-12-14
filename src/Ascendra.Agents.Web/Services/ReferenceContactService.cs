using Ascendra.Agents.Web.Infrastructure;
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

            await using (var duplicate = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM crm_contactos_operativos
                    WHERE upper(btrim(cliente_unico)) = upper(btrim(@client)) AND telefono = @phone
                    UNION ALL
                    SELECT 1 FROM crm_referencias_manuales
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
            await using (var operationalContact = new NpgsqlCommand("""
                INSERT INTO crm_contactos_operativos (
                    clave_contacto, cliente_unico, telefono, nombre_referencia,
                    parentesco, origen, primera_ejecucion, ultima_ejecucion,
                    primera_visto_en, ultimo_visto_en)
                SELECT concat_ws(E'\\x1f', @client, @phone, '', @relationship, 'Referencia'),
                       @client, @phone, '', @relationship, 'Referencia',
                       actual.id_ejecucion, actual.id_ejecucion, now(), now()
                FROM crm_proceso_actual actual
                WHERE actual.id=true
                ON CONFLICT (clave_contacto) DO UPDATE SET
                    ultima_ejecucion=excluded.ultima_ejecucion,
                    ultimo_visto_en=excluded.ultimo_visto_en;
                """, connection, transaction))
            {
                operationalContact.Parameters.AddWithValue("client", normalizedClientId);
                operationalContact.Parameters.AddWithValue("phone", normalizedPhone);
                operationalContact.Parameters.AddWithValue("relationship", normalizedRelationship);
                await operationalContact.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == "23505")
        {
            throw new InvalidOperationException("Ese número ya está relacionado con este CLIENTE_UNICO.", exception);
        }
        snapshots.AppendReference(normalizedClientId, normalizedPhone, normalizedRelationship);
    }
}
