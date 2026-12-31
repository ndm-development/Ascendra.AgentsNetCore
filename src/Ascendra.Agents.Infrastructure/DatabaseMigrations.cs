using Ascendra.Agents.Domain;

namespace Ascendra.Agents.Infrastructure;

/// <summary>
/// Cambios incrementales de esquema. Para agregar una tabla o una columna en
/// el futuro sólo se añade una entrada con un identificador nuevo: PostgreSQL
/// la ejecuta una vez y la registra en application_schema_migrations.
/// </summary>
public sealed record DatabaseMigration(string Id, string Sql);

public static class DatabaseMigrations
{
    public static IReadOnlyList<DatabaseMigration> All { get; } =
    [
        new("2026-11-22-01-promesas-historial", """
            CREATE TABLE IF NOT EXISTS promesas_historial (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                id_promesa integer NOT NULL,
                accion varchar(30) NOT NULL,
                registrado_en timestamptz NOT NULL,
                registrado_por varchar(100) NOT NULL,
                datos_anteriores jsonb NOT NULL,
                datos_nuevos jsonb NULL
            );
            CREATE INDEX IF NOT EXISTS ix_promesas_historial_promesa
                ON promesas_historial (id_promesa, registrado_en DESC);
            """),
        new("2026-11-22-02-recordatorios", """
            CREATE TABLE IF NOT EXISTS recordatorios (
                id uuid PRIMARY KEY,
                agente_id varchar(100) NOT NULL,
                agente varchar(100) NOT NULL,
                cliente_unico varchar(100) NOT NULL,
                nombre_cliente varchar(300) NOT NULL,
                numero_telefono varchar(100) NOT NULL,
                fecha_recordatorio timestamptz NOT NULL,
                nota varchar(1000) NOT NULL,
                creado_en timestamptz NOT NULL,
                notificado_en timestamptz NULL,
                cancelado_en timestamptz NULL
            );
            CREATE INDEX IF NOT EXISTS ix_recordatorios_agente_fecha
                ON recordatorios (agente_id, fecha_recordatorio);
            CREATE INDEX IF NOT EXISTS ix_recordatorios_pendientes
                ON recordatorios (fecha_recordatorio)
                WHERE notificado_en IS NULL AND cancelado_en IS NULL;
            """),
        new("2026-11-27-01-crm-agent-directory", """
            CREATE TABLE IF NOT EXISTS crm_agent_directory (
                id varchar(20) PRIMARY KEY,
                first_name text NOT NULL,
                paternal_surname text NOT NULL,
                maternal_surname text NOT NULL DEFAULT '',
                display_alias text NOT NULL DEFAULT '',
                username text NOT NULL DEFAULT '',
                role varchar(20) NOT NULL CHECK (role IN ('Agente', 'Supervisor', 'Gerente', 'Director')),
                is_active boolean NOT NULL,
                revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
                updated_at timestamptz NOT NULL DEFAULT now(),
                CHECK (btrim(id) <> '' AND btrim(first_name) <> '' AND btrim(paternal_surname) <> ''),
                CHECK (NOT is_active OR btrim(username) <> '')
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_crm_agent_directory_id
                ON crm_agent_directory (lower(id));
            CREATE UNIQUE INDEX IF NOT EXISTS ux_crm_agent_directory_active_username
                ON crm_agent_directory (username) WHERE is_active;
            CREATE TABLE IF NOT EXISTS crm_agent_directory_history (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                agent_id varchar(20) NOT NULL,
                action text NOT NULL,
                recorded_at timestamptz NOT NULL DEFAULT now(),
                recorded_by text NOT NULL,
                previous_data jsonb NULL,
                new_data jsonb NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_crm_agent_directory_history_agent
                ON crm_agent_directory_history (agent_id, recorded_at DESC, id DESC);
            CREATE TABLE IF NOT EXISTS crm_agent_directory_imports (
                import_key text PRIMARY KEY,
                source_fingerprint text NOT NULL,
                people_count integer NOT NULL,
                imported_at timestamptz NOT NULL DEFAULT now()
            );
            """),
        new("2026-12-10-01-floor-support-role", """
            ALTER TABLE crm_agent_directory
                DROP CONSTRAINT IF EXISTS crm_agent_directory_role_check;
            ALTER TABLE crm_agent_directory
                ADD CONSTRAINT crm_agent_directory_role_check
                CHECK (role IN ('Agente', 'Supervisor', 'Floor Support', 'Gerente', 'Director'));
            """),
        new("2026-12-28-01-gestor-senior-role", """
            ALTER TABLE crm_agent_directory
                DROP CONSTRAINT IF EXISTS crm_agent_directory_role_check;
            ALTER TABLE crm_agent_directory
                ADD CONSTRAINT crm_agent_directory_role_check
                CHECK (role IN ('Agente', 'Supervisor', 'Floor Support', 'Gestor Senior', 'Gerente', 'Director'));
            """),
        new("2026-12-10-02-managed-agent-credentials", """
            CREATE TABLE IF NOT EXISTS crm_agent_credentials (
                agent_id varchar(20) PRIMARY KEY REFERENCES crm_agent_directory(id) ON DELETE CASCADE,
                password_hash text NOT NULL,
                updated_at timestamptz NOT NULL DEFAULT now(),
                updated_by varchar(20) NOT NULL REFERENCES crm_agent_directory(id) ON DELETE RESTRICT
            );
            CREATE TABLE IF NOT EXISTS crm_agent_credentials_history (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                agent_id varchar(20) NOT NULL REFERENCES crm_agent_directory(id) ON DELETE RESTRICT,
                action varchar(20) NOT NULL,
                recorded_at timestamptz NOT NULL DEFAULT now(),
                recorded_by varchar(20) NOT NULL REFERENCES crm_agent_directory(id) ON DELETE RESTRICT,
                previous_hash text NULL,
                new_hash text NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_crm_agent_credentials_history_agent
                ON crm_agent_credentials_history (agent_id, recorded_at DESC, id DESC);
            """),
        new(OperationalImportSchema.MigrationId, OperationalImportSchema.Sql),
        new("2026-11-27-03-operational-processing", """
            CREATE TABLE IF NOT EXISTS crm_proceso_ejecuciones (
                id_ejecucion uuid PRIMARY KEY,
                huella_fuentes text NOT NULL UNIQUE,
                version_reglas text NOT NULL,
                terminado_en timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS crm_proceso_actual (
                id boolean PRIMARY KEY DEFAULT true CHECK (id),
                id_ejecucion uuid NOT NULL REFERENCES crm_proceso_ejecuciones(id_ejecucion),
                actualizado_en timestamptz NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS crm_proceso_contactos (
                id_ejecucion uuid NOT NULL REFERENCES crm_proceso_ejecuciones(id_ejecucion),
                posicion integer NOT NULL,
                cliente_unico text NULL,
                telefono text NULL,
                nombre_referencia text NULL,
                parentesco text NULL,
                nombre_cliente text NULL,
                producto text NULL,
                saldo_total numeric NULL,
                estatus text NULL,
                origen text NULL,
                PRIMARY KEY (id_ejecucion, posicion)
            );
            CREATE TABLE IF NOT EXISTS crm_proceso_cartera (
                id_ejecucion uuid NOT NULL REFERENCES crm_proceso_ejecuciones(id_ejecucion),
                posicion integer NOT NULL,
                cliente_unico text NULL,
                nombre_cliente text NULL,
                producto text NULL,
                saldo_total numeric NULL,
                estatus text NULL,
                dia_pago text NULL,
                zona_geografica text NULL,
                telefonos jsonb NULL,
                PRIMARY KEY (id_ejecucion, posicion)
            );
            CREATE TABLE IF NOT EXISTS crm_proceso_pagos (
                id_ejecucion uuid NOT NULL REFERENCES crm_proceso_ejecuciones(id_ejecucion),
                id_pago_origen bigint NOT NULL,
                cliente_unico text NULL,
                fecha_recepcion date NULL,
                recuperacion_por_gestion numeric NULL,
                semana integer NULL,
                producto text NULL,
                concepto_calculo text NULL,
                plan_de_pago text NULL,
                zona_geografica text NULL,
                agente text NULL,
                agente_id text NULL,
                nombre_cliente text NULL,
                dia_semana text NULL,
                id_promesa_asignada text NULL,
                id_promesa_base integer NULL,
                tipo_asignacion text NULL,
                PRIMARY KEY (id_ejecucion, id_pago_origen)
            );
            CREATE TABLE IF NOT EXISTS crm_proceso_promesas (
                id_ejecucion uuid NOT NULL REFERENCES crm_proceso_ejecuciones(id_ejecucion),
                id_promesa_base integer NOT NULL,
                id_promesa text NULL,
                id_promesa_ascendra integer NULL,
                cliente_unico text NULL,
                nombre_cliente text NULL,
                numero_cliente text NULL,
                agente text NULL,
                agente_id text NULL,
                fecha_promesa date NULL,
                monto_inicial numeric NULL,
                monto_semanal numeric NULL,
                tipo_promesa text NULL,
                numero_semanas integer NULL,
                fecha_creacion timestamp without time zone NULL,
                estatus text NULL,
                PRIMARY KEY (id_ejecucion, id_promesa_base)
            );
            -- Estado actual por cliente. El corte diario es la única fuente
            -- de actividad; una ausencia desactiva, pero jamás elimina.
            CREATE TABLE IF NOT EXISTS crm_clientes_operativos (
                cliente_unico text PRIMARY KEY,
                activo boolean NOT NULL,
                id_ejecucion_actual uuid NULL REFERENCES crm_proceso_ejecuciones(id_ejecucion),
                primera_visto_en timestamptz NOT NULL DEFAULT now(),
                actualizado_en timestamptz NOT NULL DEFAULT now()
            );
            -- Libreta acumulativa: referencias cargadas y teléfonos que en
            -- algún corte vinieron en cartera. No depende de seguir activo.
            CREATE TABLE IF NOT EXISTS crm_contactos_operativos (
                id_contacto bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                clave_contacto text NOT NULL UNIQUE,
                cliente_unico text NULL,
                telefono text NULL,
                nombre_referencia text NULL,
                parentesco text NULL,
                origen text NULL,
                primera_ejecucion uuid NOT NULL REFERENCES crm_proceso_ejecuciones(id_ejecucion),
                ultima_ejecucion uuid NOT NULL REFERENCES crm_proceso_ejecuciones(id_ejecucion),
                primera_visto_en timestamptz NOT NULL DEFAULT now(),
                ultimo_visto_en timestamptz NOT NULL DEFAULT now()
            );
            CREATE INDEX IF NOT EXISTS ix_crm_proceso_contactos_cliente
                ON crm_proceso_contactos (id_ejecucion, cliente_unico);
            CREATE INDEX IF NOT EXISTS ix_crm_proceso_cartera_cliente
                ON crm_proceso_cartera (id_ejecucion, cliente_unico);
            CREATE INDEX IF NOT EXISTS ix_crm_proceso_pagos_agente
                ON crm_proceso_pagos (id_ejecucion, agente_id, fecha_recepcion);
            CREATE INDEX IF NOT EXISTS ix_crm_proceso_promesas_agente
                ON crm_proceso_promesas (id_ejecucion, agente_id, fecha_promesa);
            CREATE INDEX IF NOT EXISTS ix_crm_clientes_operativos_activo
                ON crm_clientes_operativos (activo, cliente_unico);
            CREATE INDEX IF NOT EXISTS ix_crm_contactos_operativos_cliente_telefono
                ON crm_contactos_operativos (cliente_unico, telefono);
            CREATE OR REPLACE VIEW crm_proceso_contactos_vigentes AS
                SELECT fila.* FROM crm_proceso_contactos fila
                JOIN crm_proceso_actual actual ON actual.id_ejecucion = fila.id_ejecucion;
            CREATE OR REPLACE VIEW crm_proceso_cartera_vigente AS
                SELECT fila.* FROM crm_proceso_cartera fila
                JOIN crm_proceso_actual actual ON actual.id_ejecucion = fila.id_ejecucion;
            CREATE OR REPLACE VIEW crm_proceso_pagos_vigentes AS
                SELECT fila.* FROM crm_proceso_pagos fila
                JOIN crm_proceso_actual actual ON actual.id_ejecucion = fila.id_ejecucion;
            CREATE OR REPLACE VIEW crm_proceso_promesas_vigentes AS
                SELECT fila.* FROM crm_proceso_promesas fila
                JOIN crm_proceso_actual actual ON actual.id_ejecucion = fila.id_ejecucion;
            """),
        new("2026-11-28-04-operational-nullable-contacts", """
            -- Las columnas de negocio de las tablas nuevas admiten ausencia de
            -- dato. Las llaves y la trazabilidad técnica siguen siendo la única
            -- parte obligatoria del historial acumulativo.
            ALTER TABLE crm_contactos_operativos
                ALTER COLUMN cliente_unico DROP NOT NULL,
                ALTER COLUMN telefono DROP NOT NULL,
                ALTER COLUMN nombre_referencia DROP NOT NULL,
                ALTER COLUMN parentesco DROP NOT NULL,
                ALTER COLUMN origen DROP NOT NULL;
            """),
        new("2026-11-28-05-operational-import-uploader", """
            ALTER TABLE IF EXISTS crm_import_lotes
                ADD COLUMN IF NOT EXISTS cargado_por text NULL;
            """),
        new("2026-11-28-06-operational-client-history", """
            -- Perfil acumulado independiente del corte diario: conserva el
            -- último dato conocido aunque el cliente deje la cartera vigente.
            ALTER TABLE crm_clientes_operativos
                ADD COLUMN IF NOT EXISTS nombre_cliente_ultimo text NULL,
                ADD COLUMN IF NOT EXISTS producto_ultimo text NULL,
                ADD COLUMN IF NOT EXISTS saldo_total_ultimo numeric NULL,
                ADD COLUMN IF NOT EXISTS zona_geografica_ultima text NULL;

            -- Reconstruye el perfil de los clientes ya procesados antes de
            -- introducir las columnas acumulativas. Se toma el último corte
            -- que trajo un nombre no vacío, nunca la cartera vigente a ciegas.
            WITH ultimo_perfil AS (
                SELECT DISTINCT ON (cartera.cliente_unico)
                    cartera.cliente_unico, cartera.nombre_cliente, cartera.producto,
                    cartera.saldo_total, cartera.zona_geografica
                FROM crm_proceso_cartera cartera
                JOIN crm_proceso_ejecuciones ejecucion ON ejecucion.id_ejecucion=cartera.id_ejecucion
                WHERE nullif(btrim(cartera.cliente_unico), '') IS NOT NULL
                  AND nullif(btrim(cartera.nombre_cliente), '') IS NOT NULL
                ORDER BY cartera.cliente_unico, ejecucion.terminado_en DESC, cartera.posicion
            )
            UPDATE crm_clientes_operativos cliente
            SET nombre_cliente_ultimo=COALESCE(NULLIF(btrim(cliente.nombre_cliente_ultimo), ''), perfil.nombre_cliente),
                producto_ultimo=COALESCE(NULLIF(btrim(cliente.producto_ultimo), ''), perfil.producto),
                saldo_total_ultimo=COALESCE(cliente.saldo_total_ultimo, perfil.saldo_total),
                zona_geografica_ultima=COALESCE(NULLIF(btrim(cliente.zona_geografica_ultima), ''), perfil.zona_geografica)
            FROM ultimo_perfil perfil
            WHERE cliente.cliente_unico=perfil.cliente_unico;
            """),
        new("2026-12-01-07-retain-operational-snapshots", """
            -- Los cortes son resultados derivados, no las fuentes auditables.
            -- Se conservan el vigente y el anterior; lotes, promesas,
            -- bitácora, clientes y contactos históricos no se eliminan.
            CREATE TEMP TABLE crm_proceso_ejecuciones_conservadas (
                id_ejecucion uuid PRIMARY KEY
            ) ON COMMIT DROP;
            WITH actual AS (
                SELECT id_ejecucion FROM crm_proceso_actual
            ), anterior AS (
                SELECT ejecucion.id_ejecucion
                FROM crm_proceso_ejecuciones ejecucion
                WHERE NOT EXISTS (
                    SELECT 1 FROM actual WHERE actual.id_ejecucion=ejecucion.id_ejecucion
                )
                ORDER BY ejecucion.terminado_en DESC, ejecucion.id_ejecucion DESC
                LIMIT 1
            )
            INSERT INTO crm_proceso_ejecuciones_conservadas (id_ejecucion)
            SELECT id_ejecucion FROM actual
            UNION ALL
            SELECT id_ejecucion FROM anterior;

            CREATE TABLE crm_proceso_contactos_retenido
                (LIKE crm_proceso_contactos INCLUDING DEFAULTS);
            CREATE TABLE crm_proceso_cartera_retenida
                (LIKE crm_proceso_cartera INCLUDING DEFAULTS);
            CREATE TABLE crm_proceso_pagos_retenido
                (LIKE crm_proceso_pagos INCLUDING DEFAULTS);
            CREATE TABLE crm_proceso_promesas_retenido
                (LIKE crm_proceso_promesas INCLUDING DEFAULTS);

            INSERT INTO crm_proceso_contactos_retenido
                SELECT fila.* FROM crm_proceso_contactos fila
                JOIN crm_proceso_ejecuciones_conservadas conservar USING (id_ejecucion);
            INSERT INTO crm_proceso_cartera_retenida
                SELECT fila.* FROM crm_proceso_cartera fila
                JOIN crm_proceso_ejecuciones_conservadas conservar USING (id_ejecucion);
            INSERT INTO crm_proceso_pagos_retenido
                SELECT fila.* FROM crm_proceso_pagos fila
                JOIN crm_proceso_ejecuciones_conservadas conservar USING (id_ejecucion);
            INSERT INTO crm_proceso_promesas_retenido
                SELECT fila.* FROM crm_proceso_promesas fila
                JOIN crm_proceso_ejecuciones_conservadas conservar USING (id_ejecucion);

            DROP VIEW IF EXISTS crm_proceso_contactos_vigentes;
            DROP VIEW IF EXISTS crm_proceso_cartera_vigente;
            DROP VIEW IF EXISTS crm_proceso_pagos_vigentes;
            DROP VIEW IF EXISTS crm_proceso_promesas_vigentes;
            DROP TABLE crm_proceso_contactos;
            DROP TABLE crm_proceso_cartera;
            DROP TABLE crm_proceso_pagos;
            DROP TABLE crm_proceso_promesas;

            ALTER TABLE crm_proceso_contactos_retenido RENAME TO crm_proceso_contactos;
            ALTER TABLE crm_proceso_cartera_retenida RENAME TO crm_proceso_cartera;
            ALTER TABLE crm_proceso_pagos_retenido RENAME TO crm_proceso_pagos;
            ALTER TABLE crm_proceso_promesas_retenido RENAME TO crm_proceso_promesas;

            ALTER TABLE crm_proceso_contactos
                ADD CONSTRAINT crm_proceso_contactos_pkey PRIMARY KEY (id_ejecucion, posicion),
                ADD CONSTRAINT fk_crm_proceso_contactos_ejecucion
                    FOREIGN KEY (id_ejecucion) REFERENCES crm_proceso_ejecuciones(id_ejecucion);
            ALTER TABLE crm_proceso_cartera
                ADD CONSTRAINT crm_proceso_cartera_pkey PRIMARY KEY (id_ejecucion, posicion),
                ADD CONSTRAINT fk_crm_proceso_cartera_ejecucion
                    FOREIGN KEY (id_ejecucion) REFERENCES crm_proceso_ejecuciones(id_ejecucion);
            ALTER TABLE crm_proceso_pagos
                ADD CONSTRAINT crm_proceso_pagos_pkey PRIMARY KEY (id_ejecucion, id_pago_origen),
                ADD CONSTRAINT fk_crm_proceso_pagos_ejecucion
                    FOREIGN KEY (id_ejecucion) REFERENCES crm_proceso_ejecuciones(id_ejecucion);
            ALTER TABLE crm_proceso_promesas
                ADD CONSTRAINT crm_proceso_promesas_pkey PRIMARY KEY (id_ejecucion, id_promesa_base),
                ADD CONSTRAINT fk_crm_proceso_promesas_ejecucion
                    FOREIGN KEY (id_ejecucion) REFERENCES crm_proceso_ejecuciones(id_ejecucion);

            CREATE INDEX ix_crm_proceso_contactos_cliente
                ON crm_proceso_contactos (id_ejecucion, cliente_unico);
            CREATE INDEX ix_crm_proceso_cartera_cliente
                ON crm_proceso_cartera (id_ejecucion, cliente_unico);
            CREATE INDEX ix_crm_proceso_pagos_agente
                ON crm_proceso_pagos (id_ejecucion, agente_id, fecha_recepcion);
            CREATE INDEX ix_crm_proceso_promesas_agente
                ON crm_proceso_promesas (id_ejecucion, agente_id, fecha_promesa);

            CREATE VIEW crm_proceso_contactos_vigentes AS
                SELECT fila.* FROM crm_proceso_contactos fila
                JOIN crm_proceso_actual actual ON actual.id_ejecucion=fila.id_ejecucion;
            CREATE VIEW crm_proceso_cartera_vigente AS
                SELECT fila.* FROM crm_proceso_cartera fila
                JOIN crm_proceso_actual actual ON actual.id_ejecucion=fila.id_ejecucion;
            CREATE VIEW crm_proceso_pagos_vigentes AS
                SELECT fila.* FROM crm_proceso_pagos fila
                JOIN crm_proceso_actual actual ON actual.id_ejecucion=fila.id_ejecucion;
            CREATE VIEW crm_proceso_promesas_vigentes AS
                SELECT fila.* FROM crm_proceso_promesas fila
                JOIN crm_proceso_actual actual ON actual.id_ejecucion=fila.id_ejecucion;
            """),
        new("2026-12-01-08-canonical-agent-names", """
            -- El ID es la identidad de la persona. Los nombres importados se
            -- conservan en los lotes crudos, pero las tablas operativas usan
            -- siempre la etiqueta completa del padrón.
            WITH anterior AS MATERIALIZED (
                SELECT * FROM crm_agent_directory
                WHERE id='21560'
                  AND concat_ws(' ', first_name, paternal_surname, maternal_surname)
                      IS DISTINCT FROM 'ULISES HERNANDEZ GARCIA'
            ), actualizado AS (
                UPDATE crm_agent_directory directorio
                SET first_name='ULISES', paternal_surname='HERNANDEZ', maternal_surname='GARCIA',
                    revision=directorio.revision + 1, updated_at=now()
                FROM anterior
                WHERE directorio.id=anterior.id
                RETURNING directorio.*
            )
            INSERT INTO crm_agent_directory_history (agent_id, action, recorded_by, previous_data, new_data)
            SELECT actualizado.id, 'Normalización de nombre canónico', 'migración 2026-12-01-08',
                to_jsonb(anterior), to_jsonb(actualizado)
            FROM actualizado JOIN anterior ON anterior.id=actualizado.id;

            CREATE OR REPLACE VIEW crm_agentes_canonicos AS
            SELECT btrim(id) AS agente_id,
                   concat_ws(' ', nullif(btrim(first_name), ''), nullif(btrim(paternal_surname), ''),
                       nullif(btrim(maternal_surname), '')) AS agente
            FROM crm_agent_directory
            WHERE nullif(btrim(id), '') IS NOT NULL;

            UPDATE call_dispositions destino SET agent_name=canonico.agente
            FROM crm_agentes_canonicos canonico
            WHERE lower(btrim(destino.agent_id))=lower(canonico.agente_id)
              AND destino.agent_name IS DISTINCT FROM canonico.agente;

            UPDATE promise_registrations destino SET agent_name=canonico.agente
            FROM crm_agentes_canonicos canonico
            WHERE lower(btrim(destino.agent_id))=lower(canonico.agente_id)
              AND destino.agent_name IS DISTINCT FROM canonico.agente;

            UPDATE recordatorios destino SET agente=canonico.agente
            FROM crm_agentes_canonicos canonico
            WHERE lower(btrim(destino.agente_id))=lower(canonico.agente_id)
              AND destino.agente IS DISTINCT FROM canonico.agente;

            UPDATE promesas destino SET agente=canonico.agente
            FROM crm_agentes_canonicos canonico
            WHERE lower(btrim(destino.usu_alta))=lower(canonico.agente_id)
              AND destino.agente IS DISTINCT FROM canonico.agente;

            -- Estos cortes son derivados y se pueden reponer. Se corrigen de
            -- inmediato mientras el siguiente procesamiento los vuelve a
            -- publicar desde el padrón. No se modifican lotes crudos ni
            -- promesas_historial: ambos son evidencia de su fuente/origen.
            UPDATE crm_proceso_pagos destino SET agente=canonico.agente
            FROM crm_agentes_canonicos canonico
            WHERE lower(btrim(destino.agente_id))=lower(canonico.agente_id)
              AND destino.agente IS DISTINCT FROM canonico.agente;

            UPDATE crm_proceso_promesas destino SET agente=canonico.agente
            FROM crm_agentes_canonicos canonico
            WHERE lower(btrim(destino.agente_id))=lower(canonico.agente_id)
              AND destino.agente IS DISTINCT FROM canonico.agente;
            """),
        new("2026-12-01-09-complete-agent-identity", """
            -- Un alias sólo se usa si resuelve a una única persona. Esto
            -- permite corregir IDs heredados como el texto literal NULL sin
            -- fusionar homónimos por nombre.
            CREATE OR REPLACE VIEW crm_agentes_aliases_unicos AS
            WITH base AS (
                SELECT btrim(id) AS agente_id,
                       concat_ws(' ', nullif(btrim(first_name), ''), nullif(btrim(paternal_surname), ''),
                           nullif(btrim(maternal_surname), '')) AS agente,
                       btrim(first_name) AS nombre, btrim(paternal_surname) AS paterno,
                       btrim(maternal_surname) AS materno, btrim(display_alias) AS alias_visible
                FROM crm_agent_directory
                WHERE nullif(btrim(id), '') IS NOT NULL
            ), aliases AS (
                SELECT agente_id, agente, agente AS alias FROM base
                UNION ALL SELECT agente_id, agente, concat_ws(' ', nombre, paterno) FROM base
                UNION ALL SELECT agente_id, agente, concat_ws(' ', split_part(nombre, ' ', 1), paterno) FROM base
                UNION ALL SELECT agente_id, agente, concat_ws(' ', split_part(nombre, ' ', 1), materno) FROM base
                UNION ALL SELECT agente_id, agente, alias_visible FROM base
            ), normalizados AS (
                SELECT agente_id, agente,
                       translate(lower(regexp_replace(btrim(alias), '\s+', ' ', 'g')), 'áéíóúüñ', 'aeiouun') AS llave
                FROM aliases
                WHERE nullif(btrim(alias), '') IS NOT NULL
            )
            SELECT llave, min(agente_id) AS agente_id, min(agente) AS agente
            FROM normalizados
            GROUP BY llave
            HAVING count(DISTINCT agente_id)=1;

            WITH candidatos AS (
                SELECT destino.id_promesa,
                       coalesce(directo.agente_id, alias.agente_id) AS agente_id,
                       coalesce(directo.agente, alias.agente) AS agente
                FROM promesas destino
                LEFT JOIN crm_agentes_canonicos directo
                  ON lower(btrim(destino.usu_alta))=lower(directo.agente_id)
                LEFT JOIN crm_agentes_aliases_unicos alias
                  ON alias.llave=translate(lower(regexp_replace(btrim(destino.agente), '\s+', ' ', 'g')), 'áéíóúüñ', 'aeiouun')
            )
            UPDATE promesas destino
            SET usu_alta=candidatos.agente_id, agente=candidatos.agente
            FROM candidatos
            WHERE destino.id_promesa=candidatos.id_promesa AND candidatos.agente_id IS NOT NULL
              AND (destino.usu_alta IS DISTINCT FROM candidatos.agente_id OR destino.agente IS DISTINCT FROM candidatos.agente);

            WITH candidatos AS (
                SELECT destino.id,
                       coalesce(directo.agente_id, alias.agente_id) AS agente_id,
                       coalesce(directo.agente, alias.agente) AS agente
                FROM call_dispositions destino
                LEFT JOIN crm_agentes_canonicos directo
                  ON lower(btrim(destino.agent_id))=lower(directo.agente_id)
                LEFT JOIN crm_agentes_aliases_unicos alias
                  ON alias.llave=translate(lower(regexp_replace(btrim(destino.agent_name), '\s+', ' ', 'g')), 'áéíóúüñ', 'aeiouun')
            )
            UPDATE call_dispositions destino
            SET agent_id=candidatos.agente_id, agent_name=candidatos.agente
            FROM candidatos
            WHERE destino.id=candidatos.id AND candidatos.agente_id IS NOT NULL
              AND (destino.agent_id IS DISTINCT FROM candidatos.agente_id OR destino.agent_name IS DISTINCT FROM candidatos.agente);

            WITH candidatos AS (
                SELECT destino.id,
                       coalesce(directo.agente_id, alias.agente_id) AS agente_id,
                       coalesce(directo.agente, alias.agente) AS agente
                FROM promise_registrations destino
                LEFT JOIN crm_agentes_canonicos directo
                  ON lower(btrim(destino.agent_id))=lower(directo.agente_id)
                LEFT JOIN crm_agentes_aliases_unicos alias
                  ON alias.llave=translate(lower(regexp_replace(btrim(destino.agent_name), '\s+', ' ', 'g')), 'áéíóúüñ', 'aeiouun')
            )
            UPDATE promise_registrations destino
            SET agent_id=candidatos.agente_id, agent_name=candidatos.agente
            FROM candidatos
            WHERE destino.id=candidatos.id AND candidatos.agente_id IS NOT NULL
              AND (destino.agent_id IS DISTINCT FROM candidatos.agente_id OR destino.agent_name IS DISTINCT FROM candidatos.agente);

            WITH candidatos AS (
                SELECT destino.id,
                       coalesce(directo.agente_id, alias.agente_id) AS agente_id,
                       coalesce(directo.agente, alias.agente) AS agente
                FROM recordatorios destino
                LEFT JOIN crm_agentes_canonicos directo
                  ON lower(btrim(destino.agente_id))=lower(directo.agente_id)
                LEFT JOIN crm_agentes_aliases_unicos alias
                  ON alias.llave=translate(lower(regexp_replace(btrim(destino.agente), '\s+', ' ', 'g')), 'áéíóúüñ', 'aeiouun')
            )
            UPDATE recordatorios destino
            SET agente_id=candidatos.agente_id, agente=candidatos.agente
            FROM candidatos
            WHERE destino.id=candidatos.id AND candidatos.agente_id IS NOT NULL
              AND (destino.agente_id IS DISTINCT FROM candidatos.agente_id OR destino.agente IS DISTINCT FROM candidatos.agente);

            -- El usuario autorizó normalizar las tablas fuente con identidad
            -- estable. Sus vistas vigentes se actualizan automáticamente.
            DO $$ BEGIN
                IF to_regclass('public.crm_catalogo_agentes') IS NOT NULL THEN
                    UPDATE crm_catalogo_agentes destino SET agente=canonico.agente
                    FROM crm_agentes_canonicos canonico
                    WHERE lower(btrim(destino.agente_id))=lower(canonico.agente_id)
                      AND destino.agente IS DISTINCT FROM canonico.agente;
                END IF;
                IF to_regclass('public.crm_pagos_asignados') IS NOT NULL THEN
                    UPDATE crm_pagos_asignados destino SET agente=canonico.agente
                    FROM crm_agentes_canonicos canonico
                    WHERE lower(btrim(destino.agente_id))=lower(canonico.agente_id)
                      AND destino.agente IS DISTINCT FROM canonico.agente;
                END IF;
                IF to_regclass('public.crm_promesas_conciliadas') IS NOT NULL THEN
                    UPDATE crm_promesas_conciliadas destino SET agente=canonico.agente
                    FROM crm_agentes_canonicos canonico
                    WHERE lower(btrim(destino.agente_id))=lower(canonico.agente_id)
                      AND destino.agente IS DISTINCT FROM canonico.agente;
                END IF;
                IF to_regclass('public.crm_promesas_historicas_fuente') IS NOT NULL THEN
                    ALTER TABLE crm_promesas_historicas_fuente ADD COLUMN IF NOT EXISTS agente_id text NULL;
                    UPDATE crm_promesas_historicas_fuente destino
                    SET agente_id=alias.agente_id, agente=alias.agente
                    FROM crm_agentes_aliases_unicos alias
                    WHERE alias.llave=translate(lower(regexp_replace(btrim(destino.agente), '\s+', ' ', 'g')), 'áéíóúüñ', 'aeiouun')
                      AND (destino.agente_id IS DISTINCT FROM alias.agente_id OR destino.agente IS DISTINCT FROM alias.agente);
                END IF;
            END $$;
            """),
        new("2026-12-01-10-legacy-agent-aliases", """
            -- Tres alias heredados omiten nombres/apellidos intermedios y no
            -- pueden derivarse mecánicamente del padrón. Son los únicos que
            -- se agregan de forma explícita tras contrastarlos con el mapa de
            -- IDs autorizado por Operación.
            CREATE OR REPLACE VIEW crm_agentes_aliases_unicos AS
            WITH base AS (
                SELECT btrim(id) AS agente_id,
                       concat_ws(' ', nullif(btrim(first_name), ''), nullif(btrim(paternal_surname), ''),
                           nullif(btrim(maternal_surname), '')) AS agente,
                       btrim(first_name) AS nombre, btrim(paternal_surname) AS paterno,
                       btrim(maternal_surname) AS materno, btrim(display_alias) AS alias_visible
                FROM crm_agent_directory
                WHERE nullif(btrim(id), '') IS NOT NULL
            ), manuales(agente_id, agente, alias) AS (
                VALUES
                    ('21258', 'ALFONSO ISAAC SALAZAR GONZALEZ', 'Isaac González'),
                    ('21501', 'JUAN ALBERTO LOPEZ AGUADO REYES', 'Juan Lopez'),
                    ('21472', 'JESUS ABRAHAM ALBA MORALES', 'Abraham Alba')
            ), aliases AS (
                SELECT agente_id, agente, agente AS alias FROM base
                UNION ALL SELECT agente_id, agente, concat_ws(' ', nombre, paterno) FROM base
                UNION ALL SELECT agente_id, agente, concat_ws(' ', split_part(nombre, ' ', 1), paterno) FROM base
                UNION ALL SELECT agente_id, agente, concat_ws(' ', split_part(nombre, ' ', 1), materno) FROM base
                UNION ALL SELECT agente_id, agente, alias_visible FROM base
                UNION ALL SELECT agente_id, agente, alias FROM manuales
            ), normalizados AS (
                SELECT agente_id, agente,
                       translate(lower(regexp_replace(btrim(alias), '\s+', ' ', 'g')), 'áéíóúüñ', 'aeiouun') AS llave
                FROM aliases
                WHERE nullif(btrim(alias), '') IS NOT NULL
            )
            SELECT llave, min(agente_id) AS agente_id, min(agente) AS agente
            FROM normalizados
            GROUP BY llave
            HAVING count(DISTINCT agente_id)=1;

            WITH candidatos AS (
                SELECT destino.id_promesa, alias.agente_id, alias.agente
                FROM promesas destino
                JOIN crm_agentes_aliases_unicos alias
                  ON alias.llave=translate(lower(regexp_replace(btrim(destino.agente), '\s+', ' ', 'g')), 'áéíóúüñ', 'aeiouun')
                WHERE upper(btrim(coalesce(destino.usu_alta, ''))) IN ('', 'NULL', 'N/A')
            )
            UPDATE promesas destino
            SET usu_alta=candidatos.agente_id, agente=candidatos.agente
            FROM candidatos
            WHERE destino.id_promesa=candidatos.id_promesa;

            DO $$ BEGIN
                IF to_regclass('public.crm_promesas_historicas_fuente') IS NOT NULL THEN
                    UPDATE crm_promesas_historicas_fuente destino
                    SET agente_id=alias.agente_id, agente=alias.agente
                    FROM crm_agentes_aliases_unicos alias
                    WHERE alias.llave=translate(lower(regexp_replace(btrim(destino.agente), '\s+', ' ', 'g')), 'áéíóúüñ', 'aeiouun')
                      AND (destino.agente_id IS DISTINCT FROM alias.agente_id OR destino.agente IS DISTINCT FROM alias.agente);
                END IF;
            END $$;
            """),
        new("2026-12-02-11-incremental-payment-processing", """
            -- Una ejecución completa registra esta huella al desplegar la
            -- optimización. Después, una carga semanal puede comprobar que
            -- cartera, promesas y padrón no cambiaron antes de reutilizar el
            -- corte previo para los clientes no afectados.
            ALTER TABLE crm_proceso_ejecuciones
                ADD COLUMN IF NOT EXISTS huella_fuentes_sin_pagos text NULL;

            CREATE INDEX IF NOT EXISTS ix_promesas_cliente_unico_normalizado
                ON promesas (upper(btrim(coalesce(cliente_unico, ''))));

            -- Las tablas de importación se crean dinámicamente al recibir su
            -- primer archivo. En una base ya operativa existen y se indexan
            -- aquí; para una base nueva el importador crea el mismo índice.
            DO $$ BEGIN
                IF to_regclass('public.crm_pagos') IS NOT NULL THEN
                    EXECUTE 'CREATE INDEX IF NOT EXISTS ix_crm_pagos_cliente_unico_normalizado '
                         || 'ON public.crm_pagos (upper(btrim(coalesce(cliente_unico, ''''))))';
                END IF;
                IF to_regclass('public.crm_cartera') IS NOT NULL THEN
                    EXECUTE 'CREATE INDEX IF NOT EXISTS ix_crm_cartera_cliente_unico_normalizado '
                         || 'ON public.crm_cartera (upper(btrim(coalesce(cliente_unico, ''''))))';
                END IF;
            END $$;
            """),
        new("2026-12-03-12-chat-read-receipts", """
            -- Cada mensaje privado guarda únicamente el primer instante en
            -- que su destinatario lo abrió. No aplica a mensajes generales
            -- ni permite que otro usuario declare una lectura ajena.
            ALTER TABLE chat_messages
                ADD COLUMN IF NOT EXISTS recipient_read_at timestamptz NULL;
            CREATE INDEX IF NOT EXISTS ix_chat_messages_private_unread
                ON chat_messages (recipient_username, sent_at DESC)
                WHERE recipient_username IS NOT NULL AND recipient_read_at IS NULL;
            """),
        new("2026-12-08-13-agent-rest-days", """
            -- Un descanso es semanal y recurrente. La persona se identifica
            -- exclusivamente por su ID canónico, nunca por nombre visible.
            CREATE TABLE IF NOT EXISTS crm_agent_rest_days (
                agent_id varchar(20) PRIMARY KEY
                    REFERENCES crm_agent_directory(id) ON DELETE RESTRICT,
                rest_day smallint NOT NULL CHECK (rest_day BETWEEN 1 AND 7),
                revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
                assigned_at timestamptz NOT NULL DEFAULT now(),
                assigned_by varchar(20) NOT NULL,
                updated_at timestamptz NOT NULL DEFAULT now(),
                updated_by varchar(20) NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_crm_agent_rest_days_day
                ON crm_agent_rest_days (rest_day, agent_id);

            -- Mantiene los cambios aun si una persona deja de estar activa
            -- o si se retira su asignación vigente.
            CREATE TABLE IF NOT EXISTS crm_agent_rest_days_history (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                agent_id varchar(20) NOT NULL,
                action text NOT NULL,
                recorded_at timestamptz NOT NULL DEFAULT now(),
                recorded_by varchar(20) NOT NULL,
                previous_data jsonb NULL,
                new_data jsonb NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_crm_agent_rest_days_history_agent
                ON crm_agent_rest_days_history (agent_id, recorded_at DESC, id DESC);
            """),
        new("2026-12-08-14-initial-agent-rest-days", """
            -- Carga inicial conciliada contra el padrón activo. Los datos
            -- provienen del archivo Descansos.xlsx recibido el 8 de diciembre
            -- de 2026. El nombre no interviene en la asociación: sólo el ID.
            -- Una discrepancia no cambia accesos ni detiene el arranque: se
            -- conserva en auditoría para resolverla desde Personas y accesos.
            CREATE TABLE IF NOT EXISTS crm_agent_rest_day_import_issues (
                source_key varchar(80) NOT NULL,
                agent_id varchar(20) NOT NULL,
                rest_day smallint NOT NULL CHECK (rest_day BETWEEN 1 AND 7),
                reason text NOT NULL,
                recorded_at timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY (source_key, agent_id)
            );

            DO $$
            BEGIN
                -- Comparte el candado de escrituras del padrón para no cruzar
                -- esta carga con una edición manual de descansos.
                PERFORM pg_advisory_xact_lock(831731, 1);
            END $$;

            WITH source(agent_id, rest_day) AS (
                VALUES
                    ('21534', 7::smallint), ('21512', 2::smallint),
                    ('21550', 3::smallint), ('18857', 7::smallint),
                    ('21484', 4::smallint), ('21411', 2::smallint),
                    ('21506', 3::smallint), ('21559', 2::smallint),
                    ('21560', 2::smallint), ('21593', 7::smallint),
                    ('20408', 3::smallint), ('21667', 5::smallint),
                    ('21611', 7::smallint), ('21704', 4::smallint),
                    ('21705', 4::smallint), ('21791', 4::smallint),
                    ('21790', 5::smallint), ('21794', 3::smallint),
                    ('21796', 4::smallint), ('21842', 3::smallint),
                    ('21844', 5::smallint), ('17422', 4::smallint),
                    ('21925', 2::smallint), ('21935', 3::smallint),
                    ('21990', 3::smallint), ('22035', 4::smallint),
                    ('22058', 5::smallint), ('22103', 3::smallint),
                    ('22105', 2::smallint), ('22106', 4::smallint),
                    ('19995', 2::smallint), ('22111', 4::smallint),
                    ('1722', 2::smallint), ('14653', 3::smallint),
                    ('22194', 4::smallint), ('22196', 2::smallint),
                    ('22193', 3::smallint), ('22222', 2::smallint),
                    ('22223', 3::smallint), ('22224', 4::smallint),
                    ('22225', 4::smallint)
            ), assessed AS (
                SELECT source.agent_id,
                       source.rest_day,
                       CASE
                           WHEN directory.id IS NULL THEN 'ID no localizado en el padrón actual.'
                           WHEN directory.is_active IS NOT TRUE THEN 'La persona figura inactiva en el padrón actual.'
                           WHEN current_assignment.agent_id IS NOT NULL
                                AND current_assignment.rest_day <> source.rest_day
                               THEN 'Se conserva una asignación manual con un día distinto.'
                           ELSE NULL
                       END AS issue
                FROM source
                LEFT JOIN crm_agent_directory directory ON directory.id = source.agent_id
                LEFT JOIN crm_agent_rest_days current_assignment ON current_assignment.agent_id = source.agent_id
            ), recorded_issues AS (
                INSERT INTO crm_agent_rest_day_import_issues
                    (source_key, agent_id, rest_day, reason)
                SELECT 'descansos-xlsx-2026-12-08', agent_id, rest_day, issue
                FROM assessed
                WHERE issue IS NOT NULL
                ON CONFLICT (source_key, agent_id) DO UPDATE
                    SET rest_day = EXCLUDED.rest_day,
                        reason = EXCLUDED.reason,
                        recorded_at = now()
                RETURNING agent_id
            ), inserted AS (
                INSERT INTO crm_agent_rest_days
                    (agent_id, rest_day, revision, assigned_by, updated_by)
                SELECT agent_id, rest_day, 1, 'carga-xlsx', 'carga-xlsx'
                FROM assessed
                WHERE issue IS NULL
                ON CONFLICT (agent_id) DO NOTHING
                RETURNING agent_id, rest_day, revision
            )
            INSERT INTO crm_agent_rest_days_history
                (agent_id, action, recorded_by, previous_data, new_data)
            SELECT agent_id,
                   'Carga inicial XLSX',
                   'carga-xlsx',
                   NULL,
                   jsonb_build_object('AgentId', agent_id, 'Day', rest_day, 'Revision', revision)
            FROM inserted;
            """),
        new("2026-12-09-15-agent-assignments", """
            -- Cartera manual por CLIENTE_UNICO. Las asignaciones inactivas y
            -- cada movimiento se conservan; nunca se borra la evidencia.
            CREATE TABLE IF NOT EXISTS crm_assignment_loads (
                id_load uuid PRIMARY KEY,
                kind text NOT NULL,
                file_name text NULL,
                source_fingerprint text NULL,
                loaded_by varchar(20) NOT NULL,
                source_rows integer NOT NULL CHECK (source_rows >= 0),
                loaded_at timestamptz NOT NULL DEFAULT now()
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_crm_assignment_loads_source
                ON crm_assignment_loads (kind, source_fingerprint)
                WHERE source_fingerprint IS NOT NULL;

            CREATE TABLE IF NOT EXISTS crm_assignment_accounts (
                cliente_unico text PRIMARY KEY,
                nombre_cte text NULL,
                nombre_producto text NULL,
                saldo_total numeric NULL,
                dique text NULL,
                producto_grupo text NOT NULL,
                dique_grupo text NOT NULL,
                agente_id varchar(20) NULL REFERENCES crm_agent_directory(id) ON DELETE RESTRICT,
                activo boolean NOT NULL DEFAULT true,
                es_goteo boolean NOT NULL DEFAULT false,
                anclada_por_promesa boolean NOT NULL DEFAULT false,
                id_promesa_ancla integer NULL,
                anclada_en timestamptz NULL,
                updated_at timestamptz NOT NULL DEFAULT now(),
                updated_by varchar(20) NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_crm_assignment_accounts_agent_active
                ON crm_assignment_accounts (agente_id, cliente_unico) WHERE activo IS TRUE;
            CREATE INDEX IF NOT EXISTS ix_crm_assignment_accounts_active_stratum
                ON crm_assignment_accounts (producto_grupo, dique_grupo, agente_id) WHERE activo IS TRUE;

            CREATE TABLE IF NOT EXISTS crm_assignment_history (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                load_id uuid NOT NULL REFERENCES crm_assignment_loads(id_load),
                cliente_unico text NOT NULL,
                action text NOT NULL,
                recorded_at timestamptz NOT NULL DEFAULT now(),
                recorded_by varchar(20) NOT NULL,
                previous_data jsonb NULL,
                new_data jsonb NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_crm_assignment_history_client
                ON crm_assignment_history (cliente_unico, recorded_at DESC, id DESC);
            """),
        new("2026-12-09-16-assignment-client-name", """
            ALTER TABLE crm_assignment_accounts ADD COLUMN IF NOT EXISTS nombre_cte text NULL;
            """),
        new("2026-12-09-17-assignment-drip-label", """
            ALTER TABLE crm_assignment_accounts ADD COLUMN IF NOT EXISTS es_goteo boolean NOT NULL DEFAULT false;
            """),
        new("2026-12-09-18-single-user-sessions", """
            -- Una sola sesión vigente por persona. Reemplazar session_id
            -- invalida cualquier navegador anterior sin guardar historial.
            CREATE TABLE IF NOT EXISTS crm_agent_sessions (
                agent_id varchar(20) PRIMARY KEY REFERENCES crm_agent_directory(id) ON DELETE CASCADE,
                session_id uuid NOT NULL,
                started_at timestamptz NOT NULL DEFAULT now(),
                last_checked_at timestamptz NOT NULL DEFAULT now()
            );
            """),
        new("2026-12-09-19-assignment-drip-date", """
            ALTER TABLE crm_assignment_accounts
                ADD COLUMN IF NOT EXISTS goteo_at timestamptz NULL;
            UPDATE crm_assignment_accounts
               SET goteo_at = updated_at
             WHERE es_goteo IS TRUE AND goteo_at IS NULL;
            """),
        new("2026-12-14-01-manual-reference-contacts", """
            -- Permite varias cargas vigentes de referencias. Las demás fuentes
            -- conservan un único lote vigente por conjunto y origen.
            DROP INDEX IF EXISTS ux_crm_import_lotes_vigente;
            CREATE UNIQUE INDEX IF NOT EXISTS ux_crm_import_lotes_vigente
                ON crm_import_lotes (conjunto, clave_origen)
                WHERE vigente IS TRUE AND conjunto <> 'referencias';

            -- Números agregados desde la búsqueda de clientes. Se mantienen
            -- separados de los lotes Excel para que una carga posterior nunca
            -- pueda reemplazar el enriquecimiento capturado por los agentes.
            CREATE TABLE IF NOT EXISTS crm_referencias_manuales (
                _id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                cliente_unico text NOT NULL,
                telefono text NOT NULL,
                parentesco text NOT NULL,
                referencia text NULL,
                agregado_por text NULL,
                agregado_en timestamptz NOT NULL DEFAULT now(),
                CONSTRAINT ck_crm_referencias_manuales_phone
                    CHECK (telefono ~ '^[0-9]{10}$'),
                CONSTRAINT ck_crm_referencias_manuales_relationship
                    CHECK (parentesco IN ('Titular', 'Padre', 'Madre', 'Hermano', 'Vecino', 'Pareja', 'Tio', 'Compañero de trabajo', 'Jefe'))
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_crm_referencias_manuales_cliente_telefono
                ON crm_referencias_manuales (upper(btrim(cliente_unico)), telefono);
            CREATE INDEX IF NOT EXISTS ix_crm_referencias_manuales_cliente
                ON crm_referencias_manuales (upper(btrim(cliente_unico)), _id);
            """),
        new("2026-12-15-01-incremental-payment-lookups", """
            -- Las cargas de pagos consultan sólo los clientes afectados. Estos
            -- índices evitan recorrer el histórico completo al conservar el
            -- corte anterior y actualizar promesas dirigidas.
            CREATE INDEX IF NOT EXISTS ix_crm_proceso_pagos_cliente
                ON crm_proceso_pagos (id_ejecucion, cliente_unico);
            CREATE INDEX IF NOT EXISTS ix_crm_proceso_promesas_cliente
                ON crm_proceso_promesas (id_ejecucion, cliente_unico);
            """),
        new("2026-12-18-01-payment-promise-validation", """
            -- Decisiones administrativas separadas de los lotes y de los
            -- cortes derivados. Una revisión nunca duplica ni modifica el
            -- pago crudo; conserva sus claves y una copia mínima para historial.
            CREATE TABLE IF NOT EXISTS crm_pago_promesa_validaciones (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                id_pago_origen bigint NOT NULL,
                id_promesa integer NOT NULL REFERENCES promesas(id_promesa) ON DELETE RESTRICT,
                id_promesa_visible text NOT NULL DEFAULT '',
                cliente_unico text NOT NULL DEFAULT '',
                nombre_cliente text NOT NULL DEFAULT '',
                agente text NOT NULL DEFAULT '',
                agente_id text NOT NULL DEFAULT '',
                fecha_recepcion timestamp without time zone NULL,
                fecha_creacion_promesa timestamptz NULL,
                fecha_promesa date NULL,
                recuperacion numeric NOT NULL DEFAULT 0,
                tipo_asignacion text NOT NULL DEFAULT '',
                motivo text NOT NULL,
                estatus text NOT NULL CHECK (estatus IN ('Aprobado', 'Movido a Orgánico')),
                resuelto_en timestamptz NOT NULL DEFAULT now(),
                resuelto_por text NOT NULL,
                UNIQUE (id_pago_origen, id_promesa)
            );
            CREATE INDEX IF NOT EXISTS ix_crm_pago_promesa_validaciones_promesa
                ON crm_pago_promesa_validaciones (id_promesa, resuelto_en DESC);
            CREATE INDEX IF NOT EXISTS ix_crm_pago_promesa_validaciones_pago
                ON crm_pago_promesa_validaciones (id_pago_origen, resuelto_en DESC);
            """),
        // Corrección de dos pares cliente/teléfono. Conservar los lotes y los cortes históricos.
        new("2026-12-23-01-retirar-referencias-incorrectas", $"""
            SELECT pg_advisory_xact_lock(831731, 3);
            WITH retirados AS (
                DELETE FROM crm_contactos_operativos
                WHERE origen='Referencia'
                  AND encode(sha256(convert_to(cliente_unico || '|' || telefono, 'UTF8')), 'hex')
                      IN ('{WithdrawnReferences.First}',
                          '{WithdrawnReferences.Second}')
                RETURNING cliente_unico, telefono
            )
            DELETE FROM crm_proceso_contactos c USING retirados r, crm_proceso_actual a
            WHERE a.id AND c.id_ejecucion=a.id_ejecucion AND c.origen='Referencia'
              AND c.cliente_unico=r.cliente_unico AND c.telefono=r.telefono;
            """),
        new("2026-12-30-01-assignment-read-acceleration", """
            -- Índices específicos para la pantalla personal de asignación.
            -- El historial de promesas se filtra por los campos JSON que
            -- identifican al agente y al cliente.
            CREATE INDEX IF NOT EXISTS ix_promesas_historial_assignment_agent_client
                ON promesas_historial
                    ((datos_nuevos->>'usu_alta'), (datos_nuevos->>'cliente_unico'),
                     registrado_en DESC, id DESC)
                WHERE accion='Reparto de promesas';
            CREATE INDEX IF NOT EXISTS ix_promesas_agent_client
                ON promesas (usu_alta, cliente_unico, id_promesa);

            -- El conteo semanal por agente puede acotar primero por identidad
            -- y fecha, sin transformar cada fila durante el escaneo.
            CREATE INDEX IF NOT EXISTS ix_call_dispositions_agent_recorded_client
                ON call_dispositions
                    (lower(btrim(agent_id)), recorded_at, upper(btrim(client_id)));
            """),
        new("2026-12-31-01-agent-appearance", """
            CREATE TABLE IF NOT EXISTS crm_agent_appearance (
                agent_id varchar(20) PRIMARY KEY REFERENCES crm_agent_directory(id) ON DELETE CASCADE,
                appearance text NOT NULL CHECK (appearance IN
                    ('Light', 'Dark', 'Pink', 'Sierra', 'Aurora', 'Oceano', 'Ambar', 'Kintsugi')),
                revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
                updated_by varchar(20) NOT NULL,
                updated_at timestamptz NOT NULL DEFAULT now()
            );
            """),
    ];
}
