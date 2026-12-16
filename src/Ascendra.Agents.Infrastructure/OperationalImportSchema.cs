namespace Ascendra.Agents.Infrastructure;

public static class OperationalImportSchema
{
    public const string MigrationId = "2026-11-27-02-operational-imports";
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS crm_import_lotes (
            id_lote uuid PRIMARY KEY,
            conjunto text NULL,
            clave_origen text NULL,
            archivo_origen text NULL,
            hoja_origen text NULL,
            sha256 text NULL,
            version_lector integer NULL,
            filas integer NULL,
            columnas jsonb NULL,
            vigente boolean NULL,
            cargado_en timestamptz NULL,
            cargado_por text NULL
        );
        ALTER TABLE crm_import_lotes ADD COLUMN IF NOT EXISTS cargado_por text NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_crm_import_lotes_huella
            ON crm_import_lotes (conjunto, clave_origen, sha256, version_lector);
        -- Las referencias forman una libreta acumulativa: cada Excel nuevo
        -- conserva los lotes anteriores. El resto de fuentes mantiene un solo
        -- lote vigente por conjunto y origen. La migración de la aplicación
        -- crea o ajusta este índice una sola vez; no lo eliminamos durante
        -- cada carga porque eso bloquea el recálculo que corre en paralelo.
        CREATE UNIQUE INDEX IF NOT EXISTS ux_crm_import_lotes_vigente
            ON crm_import_lotes (conjunto, clave_origen)
            WHERE vigente IS TRUE AND conjunto <> 'referencias';
        """;
}
