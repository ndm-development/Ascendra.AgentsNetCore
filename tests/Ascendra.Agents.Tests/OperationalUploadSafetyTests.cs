using System.Security.Claims;
using Ascendra.Agents.Web.Auth;
using Ascendra.Agents.Application;
using Ascendra.Agents.Domain;
using Ascendra.Agents.Infrastructure;
using Ascendra.Agents.Web.Infrastructure;
using Ascendra.Agents.Web.Services;
using ClosedXML.Excel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Ascendra.Agents.Tests;

public sealed class OperationalUploadSafetyTests
{
    private static readonly DateOnly Cutoff = new(2026, 8, 10);

    [PostgresFact]
    public async Task EarlyPaymentStillBlocksAnotherAgentAtLookupAndSave()
    {
        await using var test = await TestDatabase.CreateAsync();
        await using var source = NpgsqlDataSource.Create(test.ConnectionString);
        await SeedAsync(test, source);
        await Execute(source, """
            INSERT INTO promesas (cliente_unico, agente, numero_cliente, fecha_promesa, monto_inicial, monto_semanal,
                tipo_promesa, numero_semanas, fecha_creacion, usu_alta, estatus)
            VALUES ('002','Anterior','5522223333',(now() AT TIME ZONE 'America/Mexico_City')::date,42,42,'Parcial',1,'2026-08-01 15:00:00+00','I','Vigente');
            """);
        using var host = new DirectoryTestHost(test.Service, postgres: true);
        var processing = new OperationalProcessingService(new PostgresOperationalProcessingRepository(test.Database));
        var options = Options.Create(new OperationalProcessingOptions { UsePostgres = true });
        var snapshots = new ExcelSnapshotStore(host.DataOptions, host.Environment, test.Service, host.DirectoryOptions,
            options, processing, NullLogger<ExcelSnapshotStore>.Instance);
        var service = new PromiseRegistrationService(snapshots, test.Database, test.Service, host.DirectoryOptions,
            options, new PromiseOperationalRecalculationScheduler(options, NullLogger<PromiseOperationalRecalculationScheduler>.Instance),
            NullLogger<PromiseRegistrationService>.Instance);

        await processing.ProcessAsync(Cutoff);
        await snapshots.RefreshAsync();
        Assert.Equal("Activa", Assert.Single(snapshots.Current.Promises, p => p.ClientId == "002").Status);
        var lookup = await service.LookupClientAsync("002", requestingAgentId: "A");
        Assert.Equal("I", lookup.ActivePromise?.AgentId);
        var today = OperationalClock.Date(DateTimeOffset.UtcNow);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RegisterAsync("002", "5522223333", today, 0m, 500m, 1, "Recurrencia", "A"));
        Assert.Contains("Otro agente", error.Message);
    }

    [Theory]
    [InlineData("Activa", 23, true)]
    [InlineData("Pagada", 27, true)]
    [InlineData("Activa", 28, false)]
    [InlineData("No validada", 23, false)]
    [InlineData("Esperando Pago", 23, true)]
    public void PaymentDoesNotReleasePromiseEarly(string status, int day, bool expected) =>
        Assert.Equal(expected, PromiseRegistrationService.ProtectsPromise(status, new(2026, 12, 27), new(2026, 12, day)));

    [PostgresFact]
    public async Task ReassignedPromiseReachesPersonalViewThenPaidRecoveryAndExportAfterProcessing()
    {
        await using var test = await TestDatabase.CreateAsync();
        await using var source = NpgsqlDataSource.Create(test.ConnectionString);
        await SeedAsync(test, source);
        await Execute(source, """
            INSERT INTO promesas (cliente_unico, agente, numero_cliente, fecha_promesa, monto_inicial, monto_semanal,
                tipo_promesa, numero_semanas, fecha_creacion, usu_alta, estatus)
            VALUES ('002','Anterior','5522223333','2026-08-11',42,42,'Parcial',1,'2026-08-09 15:00:00+00','I','Vigente');
            """);
        using var host = new DirectoryTestHost(test.Service, postgres: true);
        var processing = new OperationalProcessingService(new PostgresOperationalProcessingRepository(test.Database));
        var options = Options.Create(new OperationalProcessingOptions { UsePostgres = true });
        var snapshots = new ExcelSnapshotStore(host.DataOptions, host.Environment, test.Service, host.DirectoryOptions,
            options, processing, NullLogger<ExcelSnapshotStore>.Instance);
        var service = new PromiseRegistrationService(snapshots, test.Database, test.Service, host.DirectoryOptions,
            options, new PromiseOperationalRecalculationScheduler(options, NullLogger<PromiseOperationalRecalculationScheduler>.Instance),
            NullLogger<PromiseRegistrationService>.Instance);
        var session = new DashboardSession();
        session.Apply(new ClaimsPrincipal(new ClaimsIdentity(new[] {
            new Claim(ClaimTypes.Role, "Agente"), new Claim(AgentClaimTypes.AgentId, "A")
        }, "test")));
        var queries = new DashboardQueries(snapshots, session);
        await processing.ProcessAsync(Cutoff);
        await snapshots.RefreshAsync();
        Assert.True(snapshots.Health.IsReady, snapshots.Health.Message);
        var manager = DirectoryRulesTests.Person("M", "Gerente").ToUser();
        var data = await service.GetDistributionAsync(manager);
        await service.RedistributeAsync(manager, data.Monday, Assert.Single(data.Sources), data.Targets);
        var effective = PromiseRegistrationService.ApplyStoredEdits(snapshots.Current.Promises,
            await service.GetCrossSourceAsync(), await service.GetDeletedCrossSourceEntriesAsync());
        Assert.Equal("002", Assert.Single(queries.Scope(effective).Promises).ClientId);
        Assert.Equal(0m, Assert.Single(queries.WeeklyAgentRecoveryRanking(33), r => r.IsCurrentUser).Recovery);

        await new PostgresOperationalImportRepository(source).ImportAsync(Payment("after-transfer", 33, 42m) with
            { Rows = [new(2, ["002", 2026, 33, new DateTime(2026, 8, 10), 42m])] });
        await processing.ProcessAsync(Cutoff);
        await snapshots.RefreshAsync();
        Assert.Equal(42m, Assert.Single(queries.WeeklyAgentRecoveryRanking(33), r => r.IsCurrentUser).Recovery);
        Assert.Equal("A", Assert.Single(queries.PromiseExport(queries.Scope(), 33, null, null, null, null)).AgentId);
        Assert.Equal(42m, Assert.Single(queries.Scope().Payments).Recovery);
    }

    [PostgresFact]
    public async Task ManualReferenceCanRecordDispositionBeforeRefreshOnlyForItsClient()
    {
        await using var test = await TestDatabase.CreateAsync();
        await using var source = NpgsqlDataSource.Create(test.ConnectionString);
        await test.Service.SeedIfEmptyAsync(TestDatabase.Roster, "test-roster");
        await Execute(source, "INSERT INTO crm_clientes_operativos (cliente_unico, activo) VALUES ('001', true), ('002', true)");
        using var host = new DirectoryTestHost(test.Service, postgres: true);
        var snapshots = host.Snapshots;
        var references = new ReferenceContactService(test.Database, snapshots);
        var calls = new CallDispositionService(snapshots, Options.Create(new CallDispositionOptions()),
            host.Environment, test.Database, test.Service, host.DirectoryOptions, NullLogger<CallDispositionService>.Instance);
        const string phone = "5512345678";
        await references.AddAsync("001", phone, "Titular", "A");
        Assert.False(snapshots.Current.ContactsByPhone.ContainsKey(phone));
        Assert.Equal("001", Assert.Single(await references.FindPersistedByPhoneAsync(phone)).ClientId);

        var history = await calls.RecordAsync("001", phone, "No Contacto", "Número inexistente",
            "Predictivo", "Prueba", "A", "Agente");
        Assert.Equal(phone, Assert.Single(history.Entries).Phone);
        await Assert.ThrowsAsync<InvalidOperationException>(() => calls.RecordAsync("002", phone,
            "No Contacto", "Número inexistente", "Predictivo", null, "A", "Agente"));
        Assert.Empty((await calls.GetHistoryAsync("002")).Entries);
    }

    [PostgresFact]
    public async Task WebWorkbooksReachClientSearchAndPaymentTotalsWithoutDuplicatingRows()
    {
        await using var test = await TestDatabase.CreateAsync();
        await using var source = NpgsqlDataSource.Create(test.ConnectionString);
        await SeedAsync(test, source);
        var processing = new OperationalProcessingService(new PostgresOperationalProcessingRepository(test.Database));
        var uploader = new OperationalUploadService(new(), new(new PostgresOperationalImportRepository(test.Database)),
            processing, new(new PostgresAssignmentRepository(test.Database), test.Service), new TestLifetime(),
            NullLogger<OperationalUploadService>.Instance);
        using var host = new DirectoryTestHost(test.Service, postgres: true);
        var snapshots = new ExcelSnapshotStore(host.DataOptions, host.Environment, test.Service, host.DirectoryOptions,
            Options.Create(new OperationalProcessingOptions { UsePostgres = true }), processing, NullLogger<ExcelSnapshotStore>.Instance);
        var queries = new DashboardQueries(snapshots, new DashboardSession());
        using var payments = new XLWorkbook();
        var sheet = payments.AddWorksheet("Segmento");
        sheet.Cell(1, 1).InsertData(new object[][] {
            ["CLIENTE_UNICO", "Año", "Semana", "Fecha_Recepción", "Recuperación_por_Gestión"],
            ["003", 2026, 51, new DateTime(2026, 12, 16), 25.75m],
            ["003", 2026, 51, new DateTime(2026, 12, 16), 25.75m] });
        using var paymentStream = new MemoryStream();
        payments.SaveAs(paymentStream);
        paymentStream.Position = 0;
        var paymentPreview = await uploader.PrepareAsync(OperationalUploadKind.Payments, "Semana51.xlsx", paymentStream);
        // Aprovisionar en la base aislada las columnas derivadas que ya existen en la fuente web.
        await new PostgresOperationalImportRepository(source).ImportAsync(paymentPreview.Batches.Single() with
            { Fingerprint = "prior-week", Rows = [] });
        var schema = await SchemaAsync(source);
        using var portfolio = new XLWorkbook();
        portfolio.AddWorksheet("CARTERA").Cell(1, 1).InsertData(new object[][] {
            ["CLIENTE_UNICO", "NOMBRE_CTE", "TELEFONO1"],
            ["003", "Cliente nuevo", "5599991111"], ["004", "Sin número", ""] });
        using var stream = new MemoryStream();
        portfolio.SaveAs(stream);
        stream.Position = 0;
        var preview = await uploader.PrepareAsync(OperationalUploadKind.Portfolio, "Cartera.xlsx", stream);
        var receipt = await uploader.PublishAsync(preview, "M");
        Assert.Null((await receipt.Completion.WaitAsync(TimeSpan.FromSeconds(20))).Error);
        await snapshots.RefreshAsync();
        Assert.True(snapshots.Health.IsReady, snapshots.Health.Message);
        Assert.Equal("003", Assert.Single(queries.FindContacts("5599991111", true)).Contact.ClientId);
        Assert.Equal("Cliente nuevo", Assert.Single(queries.FindContacts("003", false)).Contact.ClientName);
        Assert.Equal("Sin número", Assert.Single(queries.FindContacts("004", false)).Contact.ClientName);
        Assert.False(snapshots.Current.ContactsByClientId.ContainsKey("004"));
        Assert.Empty(queries.FindContacts("005", false));

        var published = await uploader.PublishAsync(paymentPreview, "M");
        Assert.True(published.Imported);
        Assert.Null((await published.Completion.WaitAsync(TimeSpan.FromSeconds(20))).Error);
        await snapshots.RefreshAsync();
        var current = snapshots.Current;
        var visible = current.Payments.Concat(current.OrganicPayments).Where(p => p.Week == 51).ToArray();
        Assert.Equal(2, visible.Length);
        Assert.Equal(51.50m, visible.Sum(p => p.Recovery));
        var repeated = await uploader.PublishAsync(paymentPreview, "M");
        Assert.False(repeated.Imported);
        Assert.Null((await repeated.Completion.WaitAsync(TimeSpan.FromSeconds(20))).Error);
        await snapshots.RefreshAsync();
        Assert.Same(current, snapshots.Current);
        Assert.Equal(2L, await Scalar(source, "SELECT count(*) FROM crm_pagos WHERE semana=51"));
        Assert.Equal(schema, await SchemaAsync(source));
    }

    private sealed class TestLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => default;
        public CancellationToken ApplicationStopped => default;
        public void StopApplication() { }
    }

    [PostgresFact]
    public async Task PublicationSucceedsWhileAnotherTransactionReadsLotsAndSourcesWithoutAnyDdl()
    {
        await using var test = await TestDatabase.CreateAsync();
        await using var source = NpgsqlDataSource.Create(test.ConnectionString);
        await SeedAsync(test, source);
        var production = new PostgresOperationalImportRepository(test.Database);
        var schema = await SchemaAsync(source);
        // Cualquier DDL, incluso IF NOT EXISTS, hace fallar esta prueba.
        await Execute(source, """
            CREATE FUNCTION reject_upload_ddl() RETURNS event_trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'Una carga normal no debe ejecutar DDL'; END $$;
            CREATE EVENT TRIGGER reject_upload_ddl ON ddl_command_start EXECUTE FUNCTION reject_upload_ddl();
            """);
        await using var readerConnection = await source.OpenConnectionAsync();
        await using var reading = await readerConnection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("SELECT count(*) FROM crm_pagos_vigentes; SELECT count(*) FROM crm_cartera_vigentes", readerConnection, reading))
            await command.ExecuteNonQueryAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var result = await production.ImportAsync(Payment("payments-v2", 33, 42m), timeout.Token);
        Assert.True(result.Current);
        Assert.True(result.Imported);
        Assert.Equal(schema, await SchemaAsync(source));
        Assert.Equal(42m, await Scalar(source, "SELECT sum(recuperacion_por_gestion) FROM crm_pagos_vigentes WHERE semana=33"));
        await reading.RollbackAsync();
        // Se retira únicamente el guardián de la base temporal de pruebas.
        await Execute(source, "DROP EVENT TRIGGER reject_upload_ddl");
    }

    [PostgresFact]
    public async Task UnknownColumnIsRejectedWithoutChangingSchemaLotsOrRelations()
    {
        await using var test = await TestDatabase.CreateAsync();
        await using var source = NpgsqlDataSource.Create(test.ConnectionString);
        await SeedAsync(test, source);
        var schema = await SchemaAsync(source);
        var lots = await RowsAsync(source, "crm_import_lotes");
        var batch = Payment("unknown-column", 33, 42m);
        batch = batch with
        {
            Columns = batch.Columns.Append(new("inesperada", "Inesperada", ImportValueType.Text)).ToArray(),
            Rows = [new(2, batch.Rows[0].Values.Append("nuevo").ToArray())]
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PostgresOperationalImportRepository(test.Database).ImportAsync(batch));
        Assert.Equal(schema, await SchemaAsync(source));
        Assert.Equal(lots, await RowsAsync(source, "crm_import_lotes"));
    }

    [PostgresFact]
    public async Task ReferencesKeepPaymentsPromisesPortfolioAndUnrelatedTablesExactlyIntact()
    {
        await using var test = await TestDatabase.CreateAsync();
        await using var source = NpgsqlDataSource.Create(test.ConnectionString);
        await SeedAsync(test, source);
        var processing = new OperationalProcessingService(new PostgresOperationalProcessingRepository(test.Database));
        var before = await processing.ProcessAsync(Cutoff);
        var schema = await SchemaAsync(source);
        string[] untouched = ["promesas", "promesas_historial", "crm_agent_directory", "crm_agent_rest_days", "crm_assignment_accounts", "crm_clientes_operativos", "crm_referencias_manuales"];
        var originals = new Dictionary<string, string>();
        foreach (var table in untouched) originals[table] = await RowsAsync(source, table);
        var payments = await RowsAsync(source, "crm_proceso_pagos_vigentes", " - 'id_ejecucion'");
        var promises = await RowsAsync(source, "crm_proceso_promesas_vigentes", " - 'id_ejecucion'");
        var portfolio = await RowsAsync(source, "crm_proceso_cartera_vigente", " - 'id_ejecucion'");
        await new PostgresOperationalImportRepository(test.Database).ImportAsync(References("refs-v2", "5533334444"));
        var after = await processing.ProcessReferencesIncrementallyAsync(Cutoff, ["001"]);
        Assert.NotEqual(before.Id, after.Id);
        Assert.Equal(payments, await RowsAsync(source, "crm_proceso_pagos_vigentes", " - 'id_ejecucion'"));
        Assert.Equal(promises, await RowsAsync(source, "crm_proceso_promesas_vigentes", " - 'id_ejecucion'"));
        Assert.Equal(portfolio, await RowsAsync(source, "crm_proceso_cartera_vigente", " - 'id_ejecucion'"));
        foreach (var table in untouched) Assert.Equal(originals[table], await RowsAsync(source, table));
        Assert.Equal(schema, await SchemaAsync(source));
        Assert.Equal(1L, await Scalar(source, "SELECT count(*) FROM crm_proceso_contactos_vigentes WHERE telefono='5533334444'"));
    }

    [PostgresFact]
    public async Task RepeatedAndRevisedPaymentsKeepOtherWeeksAndRetainOnlyTwoDerivedCuts()
    {
        await using var test = await TestDatabase.CreateAsync();
        await using var source = NpgsqlDataSource.Create(test.ConnectionString);
        await SeedAsync(test, source);
        var imports = new PostgresOperationalImportRepository(test.Database);
        var processing = new OperationalProcessingService(new PostgresOperationalProcessingRepository(test.Database));
        await processing.ProcessAsync(Cutoff);
        var originalWeek = await Scalar(source, "SELECT md5(jsonb_agg(to_jsonb(p) ORDER BY _id)::text) FROM crm_pagos_vigentes p WHERE semana=32");
        var schema = await SchemaAsync(source);
        var roster = await RowsAsync(source, "crm_agent_directory");
        var contacts = await RowsAsync(source, "crm_contactos_operativos");
        for (var revision = 1; revision <= 4; revision++)
        {
            var batch = Payment($"revision-{revision}", 33, revision * 10m);
            var result = await imports.ImportAsync(batch);
            Assert.True(result.Current);
            var run = await processing.ProcessPaymentsIncrementallyAsync(Cutoff, result.AffectedClientIds!);
            var repeat = await imports.ImportAsync(batch);
            Assert.False(repeat.Imported);
            Assert.True(repeat.Current);
            Assert.Equal(run.Id, (await processing.ProcessPaymentsIncrementallyAsync(Cutoff, repeat.AffectedClientIds!)).Id);
            Assert.Equal(1L, await Scalar(source, "SELECT count(*) FROM crm_import_lotes WHERE vigente AND clave_origen='pagos/2026/semana-33'"));
            Assert.Equal(revision * 10m, await Scalar(source, "SELECT sum(recuperacion_por_gestion) FROM crm_proceso_pagos_vigentes WHERE semana=33"));
            Assert.Equal(originalWeek, await Scalar(source, "SELECT md5(jsonb_agg(to_jsonb(p) ORDER BY _id)::text) FROM crm_pagos_vigentes p WHERE semana=32"));
        }
        foreach (var table in new[] { "crm_proceso_pagos", "crm_proceso_cartera", "crm_proceso_contactos", "crm_proceso_promesas" })
            Assert.Equal(2L, await Scalar(source, $"SELECT count(DISTINCT id_ejecucion) FROM {table}"));
        Assert.Equal(6L, await Scalar(source, "SELECT count(*) FROM crm_pagos")); // Dos originales + cuatro versiones reales.
        Assert.Equal(schema, await SchemaAsync(source));
        Assert.Equal(roster, await RowsAsync(source, "crm_agent_directory"));
        Assert.Equal(contacts, await RowsAsync(source, "crm_contactos_operativos"));
    }

    private static async Task SeedAsync(TestDatabase test, NpgsqlDataSource source)
    {
        await using (var initialized = await test.Database.OpenConnectionAsync()) { }
        await test.Service.SeedIfEmptyAsync(TestDatabase.Roster, "safety-test-roster");
        await test.RestDayService.SaveForManagementAsync(new AgentRestDayAssignment("A", AgentRestDay.Sunday), "M");
        var bootstrap = new PostgresOperationalImportRepository(source);
        await bootstrap.ImportAsync(Payment("payments-original", 32, 100m) with
        {
            Rows = [new(2, ["001", 2026, 32, new DateTime(2026, 8, 3), 100m]), new(3, ["002", 2026, 32, new DateTime(2026, 8, 3), 70m])]
        });
        await bootstrap.ImportAsync(new("cartera", "cartera", "Cartera.xlsx", "CARTERA", "portfolio-original",
            [new("cliente_unico", "CLIENTE_UNICO", ImportValueType.Text), new("nombre_cte", "NOMBRE_CTE", ImportValueType.Text), new("telefono1", "TELEFONO1", ImportValueType.Text)],
            [new(2, ["001", "Cliente uno", "5511112222"]), new(3, ["002", "Cliente dos", "5522223333"])]));
        await bootstrap.ImportAsync(References("refs-original", "5544445555"));
        await bootstrap.ImportAsync(new("catalogo_agentes", "catalogo_agentes", "Agentes.xlsx", "Agentes", "agents-original",
            [new("agente_id", "Agente_ID", ImportValueType.Text), new("agente", "Agente", ImportValueType.Text)], [new(2, ["10", "Alicia López García"])]));
        await Execute(source, """
            INSERT INTO promesas (cliente_unico, agente, numero_cliente, fecha_promesa, monto_inicial, monto_semanal,
                tipo_promesa, numero_semanas, fecha_creacion, usu_alta, estatus)
            VALUES ('001', 'Alicia López García', '5511112222', '2026-08-03', 1, 1, 'Parcial', 1,
                '2026-08-01 15:00:00+00', '10', 'Pendiente de pago');
            """);
    }

    [PostgresFact]
    public async Task ReferenceLoadDoesNotMarkUnprocessedPaymentsAsAlreadyProcessed()
    {
        await using var test = await TestDatabase.CreateAsync();
        await using var source = NpgsqlDataSource.Create(test.ConnectionString);
        await SeedAsync(test, source);
        var processing = new OperationalProcessingService(new PostgresOperationalProcessingRepository(test.Database));
        await processing.ProcessAsync(Cutoff);
        var imports = new PostgresOperationalImportRepository(test.Database);
        await imports.ImportAsync(Payment("pending-payments", 33, 42m));
        await imports.ImportAsync(References("refs-after-payments", "5566667777"));
        await processing.ProcessReferencesIncrementallyAsync(Cutoff, ["001"]);
        Assert.Equal(42m, await Scalar(source, "SELECT sum(recuperacion_por_gestion) FROM crm_proceso_pagos_vigentes WHERE semana=33"));
        Assert.Equal(3L, await Scalar(source, "SELECT count(*) FROM crm_proceso_pagos_vigentes"));
    }

    private static DataImportBatch Payment(string hash, int week, decimal amount) => new("pagos", $"pagos/2026/semana-{week}", $"Semana{week}.xlsx", "Segmento", hash,
        [new("cliente_unico", "Cliente_Unico", ImportValueType.Text), new("anio", "Año", ImportValueType.Integer), new("semana", "Semana", ImportValueType.Integer),
         new("fecha_recepcion", "Fecha_Recepción", ImportValueType.Timestamp), new("recuperacion_por_gestion", "Recuperación_por_Gestión", ImportValueType.Decimal)],
        [new(2, ["001", 2026, week, new DateTime(2026, 8, 10), amount])]);

    private static DataImportBatch References(string hash, string phone) => new("referencias", "referencias", "Referencias.xlsx", "Dashboard", hash,
        [new("cliente_unico", "CLIENTE_UNICO", ImportValueType.Text), new("telefono_1", "Telefono 1", ImportValueType.Text), new("referencia", "Referencia", ImportValueType.Text)],
        [new(2, ["001", phone, "Referencia de prueba"])]);

    private static async Task Execute(NpgsqlDataSource source, string sql)
    { await using var command = source.CreateCommand(sql); await command.ExecuteNonQueryAsync(); }

    private static async Task<object?> Scalar(NpgsqlDataSource source, string sql)
    { await using var command = source.CreateCommand(sql); return await command.ExecuteScalarAsync(); }

    private static async Task<string> RowsAsync(NpgsqlDataSource source, string table, string excluded = "") =>
        (string)(await Scalar(source, $"SELECT coalesce(jsonb_agg(value ORDER BY value)::text, '[]') FROM (SELECT to_jsonb(row){excluded} AS value FROM {table} row) rows"))!;

    private static async Task<string> SchemaAsync(NpgsqlDataSource source) => (string)(await Scalar(source, """
        SELECT jsonb_build_object(
            'columns', (SELECT jsonb_agg(to_jsonb(c) ORDER BY table_name, ordinal_position) FROM information_schema.columns c WHERE table_schema='public'),
            'constraints', (SELECT jsonb_agg(jsonb_build_array(conname, pg_get_constraintdef(oid)) ORDER BY conname, conrelid) FROM pg_constraint WHERE connamespace='public'::regnamespace),
            'indexes', (SELECT jsonb_agg(to_jsonb(i) ORDER BY indexname) FROM pg_indexes i WHERE schemaname='public'),
            'views', (SELECT jsonb_agg(to_jsonb(v) ORDER BY viewname) FROM pg_views v WHERE schemaname='public'))::text;
        """))!;
}
