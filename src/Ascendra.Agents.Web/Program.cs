using System.Security.Claims;
using System.IO.Compression;
using System.Threading.RateLimiting;
using Ascendra.Agents.Web.Auth;
using Ascendra.Agents.Web.Components;
using Ascendra.Agents.Web.Domain;
using Ascendra.Agents.Web.Infrastructure;
using Ascendra.Agents.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.FileProviders;

var builder = WebApplication.CreateBuilder(args);

var dataProtectionPath = builder.Configuration["Security:DataProtectionPath"];
// Render monta el disco persistente en /var/data. Al usarlo también para las
// claves de protección, una actualización no invalida las cookies de sesión.
// El valor explícito de configuración sigue teniendo prioridad.
if (string.IsNullOrWhiteSpace(dataProtectionPath) && Directory.Exists("/var/data"))
{
    dataProtectionPath = "/var/data/ascendra-protection";
}
if (!string.IsNullOrWhiteSpace(dataProtectionPath))
{
    Directory.CreateDirectory(dataProtectionPath);
    builder.Services.AddDataProtection()
        .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionPath))
        .SetApplicationName("Ascendra.Agents");
}

builder.Services.Configure<AgentDataOptions>(builder.Configuration.GetSection("Data"));
builder.Services.Configure<AgentDirectoryOptions>(builder.Configuration.GetSection("AgentDirectory"));
builder.Services.Configure<OperationalProcessingOptions>(builder.Configuration.GetSection(OperationalProcessingOptions.SectionName));
builder.Services.Configure<SecurityOptions>(builder.Configuration.GetSection("Security"));
builder.Services.Configure<ChatOptions>(builder.Configuration.GetSection(ChatOptions.SectionName));
builder.Services.Configure<CallDispositionOptions>(builder.Configuration.GetSection(CallDispositionOptions.SectionName));
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
// Reduce el tiempo de descarga del documento inicial y de los recursos de
// texto sin tocar la calidad visual ni la información que recibe el cliente.
// Fastest prioriza la latencia de Render sobre unos pocos bytes adicionales.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes
        .Concat(["application/wasm"])
        .ToArray();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider, DirectoryAuthenticationStateProvider>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddAuthorization();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "ascendra_agentes";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/login";
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = TimeSpan.FromHours(2);
        options.Events.OnValidatePrincipal = async context =>
        {
            // La comprobación dedicada necesita ver la cookie aunque su sesión
            // ya haya sido reemplazada, para poder devolver 409 al navegador.
            if (context.HttpContext.Request.Path.StartsWithSegments("/account/session-status")) return;
            var authenticator = context.HttpContext.RequestServices.GetRequiredService<AgentAuthenticator>();
            if (await authenticator.IsSessionCurrentAsync(context.Principal, context.HttpContext.RequestAborted)) return;

            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        };
    });
builder.Services.AddRateLimiter(options =>
{
    // El limitador anterior compartía un único contador para todo el servicio.
    // Un exceso de un usuario podía bloquear el acceso del resto y Render lo
    // presentaba como 503. El contador se separa por la conexión de origen.
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context =>
    {
        var partitionKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 8,
            Window = TimeSpan.FromMinutes(10),
            QueueLimit = 0,
            AutoReplenishment = true,
        });
    });
});

builder.Services.AddSingleton<ExcelSnapshotStore>();
builder.Services.AddSingleton<AgentAuthenticator>();
builder.Services.AddSingleton<OperationalAssetUrls>();
builder.Services.AddSingleton<ExcelExportService>();
builder.Services.AddScoped<DashboardSession>();
builder.Services.AddScoped<AppearancePreferences>();
builder.Services.AddScoped<DashboardQueries>();
builder.Services.AddSingleton<WhatsAppTemplateCatalog>();
builder.Services.AddSingleton<PostgresDatabase>();
builder.Services.AddSingleton<AgentCredentialService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<PostgresDatabase>());
builder.Services.AddSingleton<IOperationalProcessingRepository, PostgresOperationalProcessingRepository>();
builder.Services.AddSingleton<OperationalProcessingService>();
builder.Services.AddHostedService<OperationalProcessingWorker>();
builder.Services.AddSingleton<PromiseOperationalRecalculationScheduler>();
builder.Services.AddSingleton<IOperationalImportRepository>(provider =>
    new PostgresOperationalImportRepository(provider.GetRequiredService<PostgresDatabase>()));
builder.Services.AddSingleton<OperationalImportService>();
builder.Services.AddSingleton<OperationalWorkbookReader>();
builder.Services.AddSingleton<OperationalUploadService>();
builder.Services.AddSingleton<IAgentDirectoryRepository, PostgresAgentDirectoryRepository>();
builder.Services.AddSingleton<IAgentAppearanceRepository, PostgresAgentAppearanceRepository>();
builder.Services.AddSingleton<AgentDirectoryService>();
builder.Services.AddSingleton<IAgentRestDayRepository, PostgresAgentRestDayRepository>();
builder.Services.AddSingleton<AgentRestDayService>();
builder.Services.AddSingleton<IAssignmentRepository, PostgresAssignmentRepository>();
builder.Services.AddSingleton<AssignmentService>();
builder.Services.AddSingleton<AssignmentWorkbookReader>();
builder.Services.AddSingleton<AssignmentUploadService>();
builder.Services.AddSingleton<IHeadcountDirectorySource, PostgresHeadcountDirectorySource>();
builder.Services.AddHostedService<AgentDirectoryBootstrapService>();
builder.Services.AddHostedService<ExcelRefreshService>();
builder.Services.AddSingleton<EphemeralChatService>();
builder.Services.AddSingleton<CallDispositionService>();
builder.Services.AddSingleton<ReferenceContactService>();
builder.Services.AddSingleton<PromiseRegistrationService>();
builder.Services.AddSingleton<PaymentPromiseValidationService>();
builder.Services.AddSingleton<FollowUpReminderService>();
builder.Services.AddSingleton<MonitoringService>();
builder.Services.AddHostedService<HistoricalPromiseImportService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<EphemeralChatService>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<CallDispositionService>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<MonitoringService>());

var app = builder.Build();

// Una navegación siempre consulta el documento actualizado. Esto impide que
// un navegador mantenga una pantalla de una implementación anterior después
// de que Render termine un despliegue.
app.Use(async (context, next) =>
{
    var acceptsHtml = context.Request.Headers.Accept.Any(value =>
        value?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true);
    if (HttpMethods.IsGet(context.Request.Method) && acceptsHtml)
    {
        context.Response.Headers.CacheControl = "no-store, max-age=0, must-revalidate";
        context.Response.Headers.Pragma = "no-cache";
    }

    await next();
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/error", createScopeForErrors: true);
    app.UseHsts();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}
app.UseResponseCompression();
// Los fondos operativos viven en /assets en la raíz del proyecto, para que se
// puedan sustituir sin navegar por wwwroot. Los recursos internos conservan un
// respaldo por si la carpeta no existe en un entorno antiguo.
var operationalAssets = OperationalAssetUrls.ResolvePath(app.Environment);
if (operationalAssets is not null)
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(operationalAssets),
        RequestPath = "/assets",
        OnPrepareResponse = context =>
            context.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable",
    });
}
app.UseStaticFiles(new StaticFileOptions
{
    // Los CSS y JavaScript propios llevan versión en su URL. El navegador puede
    // reutilizarlos durante un año y recibe automáticamente una versión nueva
    // cuando se despliega un cambio. El resto conserva revalidación prudente.
    OnPrepareResponse = context =>
    {
        var path = context.Context.Request.Path;
        context.Context.Response.Headers.CacheControl =
            path.StartsWithSegments("/css") || path.StartsWithSegments("/js")
                ? "public, max-age=31536000, immutable"
                : "no-cache, max-age=0, must-revalidate";
    },
});
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.UseRateLimiter();

app.MapPost("/account/login", async (
    HttpContext context,
    IAntiforgery antiforgery,
    AgentAuthenticator authenticator,
    ExcelSnapshotStore snapshots) =>
{
    await antiforgery.ValidateRequestAsync(context);
    var form = await context.Request.ReadFormAsync();
    var username = form["username"].ToString();
    var password = form["password"].ToString();
    var returnUrl = form["returnUrl"].ToString();

    // Tras un despliegue, el corte se vuelve a cargar en memoria. Si un agente
    // intenta ingresar en esa breve ventana, lo cargamos aquí mismo en vez de
    // rechazar sus credenciales y obligarlo a recargar la página.
    if (!snapshots.Health.IsReady)
    {
        await snapshots.RefreshAsync(context.RequestAborted);
    }

    var user = await authenticator.AuthenticateAsync(username, password, context.RequestAborted);
    if (user is null)
    {
        return Results.Redirect(snapshots.Health.IsReady ? "/login?error=1" : "/login?starting=1");
    }

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, user.Username),
        new(ClaimTypes.Name, user.DisplayName),
        new(ClaimTypes.Role, user.Role),
        new(AgentClaimTypes.AgentId, user.Id ?? string.Empty),
        new(AgentClaimTypes.RegistryVersion, authenticator.RegistryVersion),
    };
    claims.Add(new(AgentClaimTypes.SessionId, await authenticator.StartSessionAsync(user, context.RequestAborted)));
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(identity),
        new AuthenticationProperties { IsPersistent = false, AllowRefresh = true });

    // Cada rol inicia en su actividad principal. Supervisión registra sus
    // propias promesas y Gerencia administra la carga operativa.
    var defaultDestination = user.IsManager
        ? "/cargas"
        : user.IsSupervisorView
            ? "/registrar-promesa"
            : user.CanManagePromises ? "/equipo" : "/registrar-promesa";
    return Results.LocalRedirect(IsSafeReturnUrl(returnUrl) ? returnUrl : defaultDestination);
}).RequireRateLimiting("login");

app.MapPost("/account/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    await antiforgery.ValidateRequestAsync(context);
    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/login");
});

// El navegador sólo solicita este endpoint tras una interacción real. Junto
// con la expiración deslizante de la cookie, así la sesión se conserva para
// quien trabaja activamente y vence a las dos horas sin actividad.
app.MapPost("/account/keepalive", async (IAntiforgery antiforgery, HttpContext context) =>
{
    await antiforgery.ValidateRequestAsync(context);
    return Results.NoContent();
}).RequireAuthorization();

app.MapGet("/account/session-status", async (HttpContext context, AgentAuthenticator authenticator,
    CancellationToken cancellationToken) =>
{
    return await authenticator.IsSessionCurrentAsync(context.User, cancellationToken)
        ? Results.NoContent()
        : Results.StatusCode(StatusCodes.Status409Conflict);
}).RequireAuthorization();

app.MapGet("/chat/attachments/{attachmentId:guid}", (Guid attachmentId, HttpContext context, EphemeralChatService chat) =>
{
    var viewer = EphemeralChatService.ParticipantFor(
        context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty,
        context.User.FindFirstValue(ClaimTypes.Name) ?? string.Empty,
        context.User.FindFirstValue(ClaimTypes.Role) ?? "Agente");
    var attachment = chat.GetAttachment(viewer, attachmentId);
    return attachment is null
        ? Results.NotFound()
        : Results.File(attachment.Path, attachment.ContentType, enableRangeProcessing: true);
}).RequireAuthorization();

app.MapGet("/recursos/escalas-negociacion/descargar", (IWebHostEnvironment environment) =>
{
    var path = Path.Combine(environment.ContentRootPath, "Resources", "Escalas de negociacion.pdf");
    return File.Exists(path)
        ? Results.File(path, "application/pdf", "Escalas de negociación.pdf")
        : Results.NotFound();
}).RequireAuthorization();

app.MapGet("/health", (ExcelSnapshotStore store) => Results.Ok(store.Health));
app.MapGet("/exports/assignment", async (
    HttpContext context,
    AssignmentService assignments,
    CallDispositionService callDispositions,
    ExcelExportService exports,
    string? query,
    string? client,
    string? name,
    string[]? product,
    string[]? type,
    string[]? managements,
    string[]? tipificacion) =>
{
    if (!OperationalPermissions.AssignmentRoles.Split(',').Any(context.User.IsInRole)) return Results.Forbid();
    var agentId = context.User.FindFirstValue(AgentClaimTypes.AgentId);
    if (string.IsNullOrWhiteSpace(agentId)) return Results.Forbid();

    var (_, accounts) = await assignments.GetForAgentAsync(agentId, context.RequestAborted);
    var term = query?.Trim();
    var selectedDispositionTypes = tipificacion?
        .Select(AssignmentDispositionType)
        .Where(type => !string.IsNullOrWhiteSpace(type))
        .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
    if (!string.IsNullOrWhiteSpace(term))
    {
        accounts = accounts.Where(account =>
            (account.ClientId?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
            || (account.ClientName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
            || (account.Dique?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
            || (account.Product?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)).ToArray();
    }

    if (selectedDispositionTypes.Count > 0)
    {
        accounts = accounts.Where(account => selectedDispositionTypes.Contains(AssignmentDispositionType(account.HighestDisposition))).ToArray();
    }
    static bool Matches(string? value, string? filter) =>
        string.IsNullOrWhiteSpace(filter) || (value?.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase) ?? false);
    var products = product?.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
    var types = type?.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
    var operationalToday = OperationalClock.Date(DateTimeOffset.UtcNow);
    string AssignmentType(AgentAssignment account) =>
        account.IsPromiseAnchored ? "promesa"
        : account.IsDrip && account.DripUploadedAt is { } uploadedAt
            && OperationalClock.Date(uploadedAt) == operationalToday
            ? "goteo"
            : "asignacion";
    accounts = accounts.Where(account =>
        Matches(account.ClientId, client) && Matches(account.ClientName, name)
        && (products.Count == 0 || products.Contains(string.IsNullOrWhiteSpace(account.Product) ? "Sin producto" : account.Product.Trim()))
        && (types.Count == 0 || types.Contains(AssignmentType(account)))).ToArray();
    if (managements is { Length: > 0 })
    {
        var counts = await callDispositions.GetWeeklyCountsForAgentAsync(agentId,
            OperationalClock.Date(DateTimeOffset.UtcNow), context.RequestAborted);
        accounts = accounts.Where(account =>
        {
            var count = counts.TryGetValue(account.ClientId, out var value) ? value : 0;
            return managements.Any(range => range switch { "0" => count == 0, "1-2" => count is 1 or 2, "3+" => count >= 3, _ => false });
        }).ToArray();
    }

    return Results.File(exports.Assignment(accounts), ExcelExportService.ExcelContentType,
        string.IsNullOrWhiteSpace(term) && selectedDispositionTypes.Count == 0
            && string.IsNullOrWhiteSpace(client) && string.IsNullOrWhiteSpace(name)
            && products.Count == 0 && types.Count == 0 && managements is not { Length: > 0 }
            ? "mi_asignacion.xlsx" : "mi_asignacion_filtrada.xlsx");
}).RequireAuthorization();
app.MapGet("/exports/payments", (
    HttpContext context,
    DashboardSession session,
    DashboardQueries queries,
    ExcelExportService exports,
    int? week,
    string? client) =>
{
    session.Apply(context.User);
    var scope = queries.FilterByClient(queries.Scope(), client);
    var isClientHistory = !string.IsNullOrWhiteSpace(client);
    var selectedWeek = week is > 0 ? week.Value : queries.CurrentWeek(scope);
    var payments = isClientHistory
        ? DashboardQueries.PaymentHistoryExport(scope)
        : queries.WeeklyPaymentExport(scope, selectedWeek);
    var content = exports.Payments(payments);
    var fileName = isClientHistory ? "mis_pagos_historial.xlsx" : $"mis_pagos_semana_{selectedWeek}.xlsx";
    return Results.File(content, ExcelExportService.ExcelContentType, fileName);
}).RequireAuthorization();

app.MapGet("/exports/promises", (
    HttpContext context,
    DashboardSession session,
    DashboardQueries queries,
    ExcelExportService exports,
    int? week,
    string? client,
    string? status,
    string? metric,
    string? day,
    string? segment) =>
{
    session.Apply(context.User);
    var scope = queries.FilterByClient(queries.Scope(), client);
    var selectedWeek = week is > 0 ? week.Value : queries.CurrentWeek(scope);
    var content = exports.Promises(queries.PromiseExport(scope, selectedWeek, status, metric, day, segment));
    return Results.File(content, ExcelExportService.ExcelContentType, $"mis_promesas_semana_{selectedWeek}.xlsx");
}).RequireAuthorization();

// Exportaciones de equipo: el alcance se vuelve a validar en el servidor para
// que un agente no pueda obtener datos de terceros mediante una URL directa.
app.MapGet("/exports/team/payments", (
    HttpContext context,
    DashboardSession session,
    DashboardQueries queries,
    ExcelExportService exports,
    string? client,
    string? agentId,
    string? agentSearch,
    DateOnly? start,
    DateOnly? end,
    string? origin) =>
{
    session.Apply(context.User);
    if (!session.HasFullAccess || session.IsGestorSenior) return Results.Forbid();
    if (start is not null && end is not null && start > end)
        return Results.BadRequest("La fecha inicial no puede ser posterior a la fecha final.");

    var scope = queries.FilterByClient(queries.TeamScope(), client);
    var selectedAgentId = TextNormalization.AgentId(agentId);
    var normalizedAgentSearch = TextNormalization.Normalize(agentSearch);
    var classification = TextNormalization.Normalize(origin);
    var payments = scope.Payments
        .Where(payment => (start is null || payment.ReceivedOn >= start)
            && (end is null || payment.ReceivedOn <= end)
            && (string.IsNullOrWhiteSpace(selectedAgentId)
                ? string.IsNullOrWhiteSpace(normalizedAgentSearch)
                    || TextNormalization.Normalize(payment.Agent).Contains(normalizedAgentSearch, StringComparison.Ordinal)
                    || TextNormalization.Normalize(payment.AgentId).Contains(normalizedAgentSearch, StringComparison.Ordinal)
                : TextNormalization.AgentId(payment.AgentId).Equals(selectedAgentId, StringComparison.OrdinalIgnoreCase))
            && (classification.Length == 0
                || classification == "organico" && (TextNormalization.IsOrganic(payment.Agent) || TextNormalization.IsOrganic(payment.AssignmentType))
                || classification == "equipo" && !TextNormalization.IsOrganic(payment.Agent) && !TextNormalization.IsOrganic(payment.AssignmentType)))
        .OrderByDescending(payment => payment.ReceivedOn)
        .ThenBy(payment => payment.ClientId, StringComparer.OrdinalIgnoreCase)
        .ToArray();
    var content = exports.Payments(payments);
    return Results.File(content, ExcelExportService.ExcelContentType, "pagos_equipo.xlsx");
}).RequireAuthorization();

app.MapGet("/exports/team/validation", async (
    HttpContext context,
    DashboardSession session,
    PaymentPromiseValidationService validations,
    ExcelExportService exports,
    string? agent,
    string? client,
    string? promiseType,
    DateOnly? createdStart,
    DateOnly? createdEnd,
    DateOnly? receivedStart,
    DateOnly? receivedEnd,
    CancellationToken cancellationToken) =>
{
    session.Apply(context.User);
    if (!session.HasFullAccess) return Results.Forbid();
    if (createdStart is not null && createdEnd is not null && createdStart > createdEnd)
        return Results.BadRequest("La fecha inicial de creación no puede ser posterior a la fecha final.");
    if (receivedStart is not null && receivedEnd is not null && receivedStart > receivedEnd)
        return Results.BadRequest("La fecha inicial de recepción no puede ser posterior a la fecha final.");

    var pending = await validations.GetPendingAsync(cancellationToken);
    var filtered = PaymentPromiseValidationService.FilterCases(
        pending, agent, client, promiseType, createdStart, createdEnd, receivedStart, receivedEnd);
    var content = exports.PaymentPromiseValidations(filtered);
    return Results.File(content, ExcelExportService.ExcelContentType, "validacion_pagos.xlsx");
}).RequireAuthorization();

app.MapGet("/exports/team/collection", (
    HttpContext context,
    DashboardSession session,
    DashboardQueries queries,
    ExcelExportService exports,
    int? week,
    string? status,
    string? view,
    string? weeks,
    string? concepts) =>
{
    session.Apply(context.User);
    if (!session.IsManager) return Results.Forbid();
    var scope = queries.FilterPaymentConcepts(queries.TeamScope(),
        (concepts ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    var selectedWeek = week is > 0 ? week.Value : queries.CurrentWeek(scope);
    if (string.Equals(view, "weekly", StringComparison.OrdinalIgnoreCase))
    {
        var selectedWeeks = (weeks ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => int.TryParse(value.TrimStart('S', 's'), out var parsed) ? parsed : 0)
            .Where(scope.Weeks.Contains)
            .Distinct()
            .Order()
            .ToArray();
        var weeklyRows = queries.CollectionWeeklyMatrix(scope, selectedWeeks.Length == 0 ? scope.Weeks : selectedWeeks, status);
        return Results.File(exports.CollectionWeeklyMatrix(weeklyRows), ExcelExportService.ExcelContentType, "comparativo_semanal.xlsx");
    }
    var rows = queries.CollectionMatrix(scope, selectedWeek, status);
    return Results.File(exports.CollectionMatrix(rows), ExcelExportService.ExcelContentType, $"cobranza_semana_{selectedWeek}.xlsx");
}).RequireAuthorization();

app.MapGet("/exports/team/promises", async (
    HttpContext context,
    DashboardSession session,
    PromiseRegistrationService registrations,
    ExcelExportService exports,
    string? client,
    string? promiseId,
    string? agentId,
    string? agentSearch,
    string? status,
    string? promiseType,
    DateOnly? promiseStart,
    DateOnly? promiseEnd,
    DateOnly? createdStart,
    DateOnly? createdEnd,
    CancellationToken cancellationToken) =>
{
    session.Apply(context.User);
    if (!session.HasFullAccess) return Results.Forbid();
    if (promiseStart is not null && promiseEnd is not null && promiseStart > promiseEnd)
        return Results.BadRequest("La fecha inicial de promesa no puede ser posterior a la fecha final.");
    if (createdStart is not null && createdEnd is not null && createdStart > createdEnd)
        return Results.BadRequest("La fecha inicial de creación no puede ser posterior a la fecha final.");

    var hasPromiseIdSearch = !string.IsNullOrWhiteSpace(promiseId);
    var selectedPromiseId = int.TryParse(promiseId?.Trim(), out var parsedPromiseId)
        ? parsedPromiseId
        : -1;
    var selectedAgentId = TextNormalization.AgentId(agentId);
    var normalizedAgentSearch = TextNormalization.Normalize(agentSearch);
    var promises = (await registrations.GetAllForTeamAsync(cancellationToken))
        .Where(promise =>
            (string.IsNullOrWhiteSpace(client) || promise.ClientId.Contains(client.Trim(), StringComparison.OrdinalIgnoreCase))
            && (!hasPromiseIdSearch || promise.IdPromise == selectedPromiseId)
            && (promiseStart is null || promise.PromiseDate >= promiseStart)
            && (promiseEnd is null || promise.PromiseDate <= promiseEnd)
            && (createdStart is null || OperationalClock.Date(promise.CreatedAt) >= createdStart)
            && (createdEnd is null || OperationalClock.Date(promise.CreatedAt) <= createdEnd)
            && (string.IsNullOrWhiteSpace(selectedAgentId)
                ? string.IsNullOrWhiteSpace(normalizedAgentSearch)
                    || TextNormalization.Normalize(promise.AgentName).Contains(normalizedAgentSearch, StringComparison.Ordinal)
                    || TextNormalization.Normalize(promise.AgentId).Contains(normalizedAgentSearch, StringComparison.Ordinal)
                : TextNormalization.AgentId(promise.AgentId).Equals(selectedAgentId, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(status) || promise.Status.Equals(status, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(promiseType) || promise.PromiseType.Equals(promiseType, StringComparison.OrdinalIgnoreCase)))
        .ToArray();
    var content = exports.DatabasePromises(promises);
    return Results.File(content, ExcelExportService.ExcelContentType, "promesas_equipo.xlsx");
}).RequireAuthorization();

// Estas promesas aún no aparecen en el corte. El identificador técnico debe
// conservarse durante el cruce para que el corte posterior las reemplace en
// Mis promesas en vez de mostrarlas dos veces.
app.MapGet("/exports/team/promise-registrations", async (
    HttpContext context,
    DashboardSession session,
    PromiseRegistrationService registrations,
    ExcelExportService exports,
    CancellationToken cancellationToken) =>
{
    session.Apply(context.User);
    if (!session.HasFullAccess) return Results.Forbid();

    var pending = await registrations.GetPendingForTeamAsync(cancellationToken);
    var content = exports.PendingPromiseRegistrations(pending);
    return Results.File(content, ExcelExportService.ExcelContentType, "promesas_ascendra_pendientes.xlsx");
}).RequireAuthorization();

// Fuente única para el proceso de cruce: histórico migrado más promesas
// creadas en Ascendra. No contiene estatus porque el notebook los calcula.
app.MapGet("/exports/team/promises-source", async (
    HttpContext context,
    DashboardSession session,
    PromiseRegistrationService registrations,
    ExcelExportService exports,
    CancellationToken cancellationToken) =>
{
    session.Apply(context.User);
    if (!session.HasFullAccess) return Results.Forbid();

    var source = await registrations.GetCrossSourceAsync(cancellationToken);
    var content = exports.PromiseCrossSource(source);
    return Results.File(content, ExcelExportService.ExcelContentType, "promesas_ascendra_para_cruce.xlsx");
}).RequireAuthorization();

// Este consolidado contiene gestiones de todos los clientes; por ello la
// autorización se valida también aquí, no sólo al ocultar la pestaña.
app.MapGet("/exports/codificacion", async (
    HttpContext context,
    DashboardSession session,
    CallDispositionService dispositions,
    ExcelExportService exports,
    string? client,
    DateOnly? start,
    DateOnly? end,
    string? agentId,
    string? agent,
    string[]? outcome,
    string[]? channel,
    string? clientStatus,
    string? phone) =>
{
    session.Apply(context.User);
    if (!session.HasFullAccess || session.IsGestorSenior) return Results.Forbid();

    var summaries = await dispositions.GetHighestWeightSummariesAsync(context.RequestAborted);
    var exactClient = summaries.FirstOrDefault(summary =>
        string.Equals(summary.ClientId, client?.Trim(), StringComparison.OrdinalIgnoreCase));
    var source = exactClient is null
        ? summaries
        : (await dispositions.GetFullHistoryAsync(exactClient.ClientId, context.RequestAborted))
            .Select(entry => new ClientDispositionSummary(
                entry.ClientId, entry.RecordedAt, entry.AgentId, entry.AgentName,
                entry.Category, entry.Result, entry.Channel, entry.Phone))
            .ToArray();
    var isHistoryExport = exactClient is not null;
    var selectedOutcomes = (outcome ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var selectedChannels = (channel ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var filtered = source
        .Where(row => (isHistoryExport || Contains(row.ClientId, client))
            && dispositions.MatchesClientStatus(row.ClientId, clientStatus)
            && (start is null || OperationalClock.Date(row.RecordedAt) >= start)
            && (end is null || OperationalClock.Date(row.RecordedAt) <= end)
            && Contains(row.AgentId, agentId)
            && Contains(row.AgentName, agent)
            && (selectedOutcomes.Count == 0 || selectedOutcomes.Contains($"{row.Category}|{row.Result}"))
            && (selectedChannels.Count == 0 || selectedChannels.Contains(row.Channel))
            && Contains(row.Phone, phone))
        .OrderByDescending(row => row.RecordedAt)
        .ToArray();
    var content = exports.Coding(filtered);
    return Results.File(content, ExcelExportService.ExcelContentType, "codificacion_clientes.xlsx");
}).RequireAuthorization();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

static bool IsSafeReturnUrl(string value) =>
    !string.IsNullOrWhiteSpace(value) && value.StartsWith('/') && !value.StartsWith("//");

static bool Contains(string value, string? query) => string.IsNullOrWhiteSpace(query)
    || value.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);

static string AssignmentDispositionType(string? disposition)
{
    const string noDisposition = "Sin tipificación";
    if (string.IsNullOrWhiteSpace(disposition)) return noDisposition;
    var separator = disposition.IndexOf('·');
    return (separator < 0 ? disposition : disposition[..separator]).Trim();
}
