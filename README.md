# Ascendra · Agentes .NET

CRM de cobranza en ASP.NET Core. PostgreSQL es la fuente operativa para padrón, cartera, contactos/referencias, pagos, cruces y estatus de promesas. Los Excel externos siguen siendo una vía de importación, no la fuente que consume el CRM en producción.

## Estructura importante

- `src/Ascendra.Agents.Web`: aplicación Blazor, seguridad, UI y gráficas.
- `src/Ascendra.Agents.Domain`: identidades y reglas del padrón, sin dependencias de infraestructura.
- `src/Ascendra.Agents.Application`: casos de uso y contrato del repositorio de personas.
- `src/Ascendra.Agents.Infrastructure`: PostgreSQL, migraciones, fuentes de lotes e implementación del proceso operativo.
- `src/Ascendra.Agents.Import`: cargador de fuentes operativas a lotes PostgreSQL.
- `tests/Ascendra.Agents.Tests`: reglas, compatibilidad y pruebas de integración PostgreSQL.
- `data/input`: mismos Excel fuente que utiliza Dash.
- `data/generated`: resultado de los scripts Python, incluyendo `CRM_Contactos.xlsx`.
- `scripts`: generador autónomo del CRM y generador local de hashes de acceso.
- `assets`: fondos y logotipo editables de Ascendra.
- `data/config`: plantillas autorizadas de WhatsApp.

## Ejecución local

1. Configura `ConnectionStrings__Ascendra` y `ASCENDRA_AGENT_CREDENTIALS_JSON`.
2. Para probar datos nuevos, impórtalos como lote con `Ascendra.Agents.Import`; no ejecutes el notebook ni `generar_crm_referencias.py` para alimentar el CRM.
3. Ejecuta:

```bash
dotnet run --project src/Ascendra.Agents.Web
```

La vista de prueba local se habilita únicamente en desarrollo mediante `Security__AllowLocalPreview=true`; usa `preview` / `preview`. Nunca actives esta opción en Render.

## Render desde GitHub

El repositorio se conecta a Render como hoy. Render construye el `Dockerfile` al recibir un push a la rama configurada; no se construyen ni publican imágenes manualmente. Hay Excel versionados y el `Dockerfile` copia `data` a la imagen; verifica la configuración del entorno antes de asumir que proceden de un disco persistente.

Configura como secretos de Render:

- `ASCENDRA_AGENT_CREDENTIALS_JSON`
- `ConnectionStrings__Ascendra`, conexión PostgreSQL utilizada por los servicios existentes y las migraciones.
- `Security__DataProtectionPath` sólo si se conecta un disco persistente para conservar sesiones entre despliegues.

Consulta el procedimiento completo y seguro en [docs/RENDER.md](docs/RENDER.md). Antes del cambio de dominio, ejecuta Dash y esta aplicación contra el mismo corte y valida: totales, alcance por agente, promesas, referencias y exportaciones.

## Padrón de agentes en PostgreSQL

`AgentDirectory__UsePostgres=true` es la modalidad publicada. El padrón fuente se carga como lote `headcount_fuente` y su vista vigente es `crm_headcount_fuente_vigentes`. Si `crm_agent_directory` está vacío, el primer arranque hace una siembra transaccional desde ese lote.

Después de esa siembra, altas, bajas, roles e historial viven en `crm_agent_directory`; un archivo antiguo ni un lote nuevo de headcount los sobrescriben. Los siguientes arranques y accesos consultan PostgreSQL sin abrir `headcount.xlsx`.

Gerente y Director administran `/usuarios`: alta, nombre, alias, usuario, rol y estado. Las bajas conservan la persona y su historial. Cada edición exige la revisión que se leyó; una edición concurrente obliga a recargar. Los nombres completos se forman con nombre y apellidos; el nombre visible se conserva como alias histórico. Los IDs siguen siendo la llave.

Las credenciales permanecen en el secreto de configuración existente. Dar de alta o cambiar un usuario requiere que su clave de acceso exista también en ese secreto. La comprobación de sesión y las escrituras consultan el estado vigente; los circuitos Blazor revalidan identidad y rol cada 15 segundos. Una falla de PostgreSQL no habilita el acceso con una copia anterior del padrón.

Las migraciones de esquema se registran en `application_schema_migrations` al iniciar el servicio PostgreSQL. Son aditivas. No desactives el selector para volver al Excel sin conciliar antes los cambios de personas; hacerlo recuperaría accesos antiguos.

## Proceso operativo desde PostgreSQL

El flujo diario es:

1. Importa la nueva cartera, pagos o referencias como lote. El importador conserva archivo, hoja, hash, semana/año de pagos y filas de origen; al terminar publica una única versión vigente en `crm_*_vigentes`.
2. Una carga nueva se procesa de inmediato. Las promesas nuevas se muestran al guardarse; sus cruces se actualizan con la siguiente carga o en una sola conciliación nocturna a las 03:00 de Ciudad de México (configurable con `OperationalProcessing:NightlyReconciliationHourMexicoCity`). Gerencia y Dirección pueden solicitar un recálculo manual excepcional desde `/cargas`.
3. El CRM lee ese corte: clientes activos de la cartera vigente, contactos/referencias enriquecidos, saldos/productos/geografía, pagos atribuidos y estatus de promesas.

No actualices directamente las filas de `crm_pagos`, `crm_cartera` ni las vistas `*_vigentes`: se perdería la procedencia y el worker no tendría una publicación de lote que detectar. La actualización correcta es importar una versión nueva; no requiere cruces manuales, notebook ni script de referencias.

## Pruebas de la migración

`dotnet test` ejecuta las reglas y la compatibilidad; las pruebas PostgreSQL requieren `ASCENDRA_TEST_DATABASE`. Sólo se aceptan hosts locales y cada prueba crea y elimina una base con nombre aleatorio. El usuario local de pruebas necesita permiso para crear bases.

Ejemplo de entorno desechable:

```bash
docker run --detach --rm --name ascendra-directory-tests -p 127.0.0.1:55439:5432 -e POSTGRES_USER=ascendra_test -e POSTGRES_PASSWORD=local-test-only -e POSTGRES_DB=ascendra_directory_tests postgres:17-alpine
export ASCENDRA_TEST_DATABASE='Host=127.0.0.1;Port=55439;Database=ascendra_directory_tests;Username=ascendra_test;Password=local-test-only'
dotnet test --no-restore
docker stop ascendra-directory-tests
```

## Carga de fuentes operativas

Gerencia y Dirección cargan los Excel desde la ruta **Cargas** del CRM. No necesitan JSON, Terminal ni credenciales de PostgreSQL. La pantalla prepara una vista previa y sólo publica después de confirmar:

- **Cartera del día:** archivo con hoja `CARTERA`. Reemplaza el corte vigente de cartera, actualiza clientes activos y conserva el historial.
- **Pagos semanales:** archivo `SemanaNN.xlsx`, hoja `Segmento`, con `Año` en cada fila. Reemplaza únicamente esa semana/año; las semanas anteriores permanecen vigentes.
- **Referencias:** archivo con hoja `Dashboard`. Enriquece la libreta junto con los teléfonos de la cartera.

Cada publicación se audita con el ID de quien la realizó. El importador conserva la huella SHA-256, fila, hoja y lote anterior. Crea tablas nuevas `crm_*`; las columnas de datos aceptan `NULL` y sus únicas claves obligatorias son técnicas. Para pagos conserva `anio`, `semana`, `semana_archivo`, `anio_iso` y `semana_iso`.

El ejecutable de importación conserva el flujo técnico de plan/aplicación para mantenimientos automatizados; la operación diaria debe usar la pantalla. Si se usa desde infraestructura, la conexión se toma de `ASCENDRA_IMPORT_CONNECTION` y nunca se registra en archivos o salida:

```bash
dotnet run --project src/Ascendra.Agents.Import -- --manifest /ruta/fuentes.json --report /ruta/plan.json
ASCENDRA_IMPORT_CONNECTION='...' dotnet run --project src/Ascendra.Agents.Import -- --manifest /ruta/fuentes.json --report /ruta/resultado.json --apply --expected /ruta/plan.json
```

La carga inicial ya dejó lotes en PostgreSQL y Web consume el corte `crm_proceso_*`. La comparación individual con el comportamiento legado todavía debe hacerse antes de retirar definitivamente los scripts históricos.
