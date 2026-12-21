using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using CoppAddresd.Api.Authorization;
using CoppAddresd.Api.BackgroundJobs;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Api.Extensions;
using CoppAddresd.Api.Middleware;
using CoppAddresd.Api.Security;
using CoppAddresd.Api.Seeders;
using CoppAddresd.Infrastructure;
using CoppAddresd.Infrastructure.HealthChecks;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Services;
using CoppAddresd.WhatsApp;
using CoppAddresd.WhatsApp.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.OpenApi.Models;
using Serilog;
using Serilog.Events;

var builder = WebApplication.CreateBuilder(args);
CoppAddresd.Shared.Security.ErpSessionValidationExtensions.AddErpSessionValidation(
    builder.Services,
    builder.Configuration
);

// Structured logging (Serilog). Sinks come from the "Serilog" configuration
// section (appsettings.Development.json enables Console + rolling compact-JSON
// file sink "logs/api-.log"). Enrich.FromLogContext exposes LogContext
// properties (CorrelationId) on every event. When no Serilog:WriteTo section
// is configured (non-Development environments) it falls back to console-only,
// preserving the previous default console logging behavior: Information for
// app code, Microsoft.AspNetCore lowered to Warning (same verbosity as
// appsettings.Example.json Logging:LogLevel), and a template that includes
// {Properties:j} so CorrelationId/RequestPath stay visible on console.
builder.Host.UseSerilog(
    (ctx, cfg) =>
    {
        cfg.ReadFrom.Configuration(ctx.Configuration).Enrich.FromLogContext();

        if (!ctx.Configuration.GetSection("Serilog:WriteTo").GetChildren().Any())
        {
            cfg.MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                .WriteTo.Console(
                    outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}"
                );
        }
    }
);

builder
    .Services.AddControllers(options =>
    {
        options.Filters.Add<CoppAddresd.Api.Localization.PatientContentLocalizationFilter>();
        options.Filters.Add<HealthAccessAuditFilter>();
    })
    .AddApplicationPart(typeof(CoppAddresd.WhatsApp.Webhook.WhatsAppWebhookController).Assembly)
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter())
    );

// Prohibido un valor por defecto de firma en el código: la clave debe venir
// de configuración segura (appsettings gitignoreado / variables de entorno /
// secrets manager). Sin ella, falla al arrancar (fail-fast, sin secretos en
// el repositorio). Se omite en modo --migrate: esa vía solo necesita la BD.
if (!args.Contains("--migrate"))
{
    var storageSignatureKey =
        builder.Configuration["Storage:SignatureKey"]
        ?? throw new InvalidOperationException(
            "Storage:SignatureKey no configurado. Define el secreto en appsettings o variables de entorno."
        );

    builder.Services.AddSingleton(new StorageSignatureService(storageSignatureKey));
    builder.Services.AddScoped<CoppAddresd.Application.Features.Nutrition.Queries.INutritionPhotoUrlSigner, NutritionPhotoUrlSigner>();
    builder.Services.AddScoped<CoppAddresd.Application.Features.Nutrition.Commands.INutritionAttachmentUrlSigner, NutritionAttachmentUrlSigner>();
}

// El flag se resuelve por entorno y admite override/reload desde configuración.
builder.Services.AddProgramAssignmentSettings(
    builder.Configuration,
    builder.Environment.IsDevelopment()
);
builder.Services.AddCoppAddresdApplicationServices(builder.Configuration);
builder.Services.AddInfrastructure(builder.Configuration);
var wellnessJourneyDemo = WellnessJourneyDemoOptions.From(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(wellnessJourneyDemo);
builder.Services.AddScoped<WellnessJourneyStore>();
if (wellnessJourneyDemo.Enabled && !args.Contains("--migrate"))
{
    builder.Services.AddScoped<WellnessJourneyMotorActivation>();
    builder.Services.AddHostedService<WellnessJourneyDemoWorker>();
}
builder.Services.AddWhatsApp(builder.Configuration, migrationsOnly: args.Contains("--migrate"));

// Las tres consultas EF se registran SIEMPRE: los handlers MediatR que las
// consumen (FindActivePatientForBindingQueryHandler, FindActivePatientByPhoneQueryHandler)
// se registran incondicionalmente con AddCoppAddresdApplicationServices, y la
// validación del grafo DI falla al arrancar si falta la dependencia. El flag
// de entorno WHATSAPP_ENABLED gobierna el COMPORTAMIENTO del canal (flow,
// schedulers, envío), no la disponibilidad de las consultas de solo lectura.
builder.Services.AddScoped<
    CoppAddresd.Application.Features.Patients.IPatientChannelQuery,
    CoppAddresd.Infrastructure.Repositories.PatientChannelQuery
>();
builder.Services.AddScoped<
    CoppAddresd.Application.Features.Patients.IPatientBindingQuery,
    CoppAddresd.Infrastructure.Repositories.PatientBindingQuery
>();
builder.Services.AddScoped<
    CoppAddresd.Application.Features.ProgramProgress.Queries.IProgramAccompanimentQuery,
    CoppAddresd.Infrastructure.Repositories.ProgramAccompanimentQuery
>();
builder.Services.ConfigureCors(builder.Configuration);
builder.Services.ConfigureJwtAuthentication(builder.Configuration);
builder.Services.AddHttpContextAccessor();
builder.Services.AddMotor365Api();
builder.Services.AddMotor365AuthPermissions();
builder.Services.AddPilotAnalyticsApi(builder.Configuration, builder.Environment);

// Solo el enlace público de ubicación tiene este límite; el protocolo SOS
// autenticado conserva sus cuotas y su ruta de activación existentes.
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("vita-tap-voice", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "unauthenticated",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 8,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
    options.AddPolicy(
        "assessment-analysis",
        context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                    ?? context.Connection.RemoteIpAddress?.ToString()
                    ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 3,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                }
            )
    );
    options.AddPolicy(
        CoppAddresd.Api.Controllers.VitaVoiceEventsController.Rate,
        context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                    ?? context.Connection.RemoteIpAddress?.ToString()
                    ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 60,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                }
            )
    );
    options.AddPolicy(
        "sos-location-links",
        context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 30,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                }
            )
    );
});

// Handler de propagación de correlation ID: AddHttpMessageHandler<T> resuelve
// el handler desde DI (obligatorio registrarlo explícitamente).
builder.Services.AddTransient<CoppAddresd.Api.Handlers.CorrelationIdDelegatingHandler>();

// Seed del catálogo de agentes (idempotente) + sync al AI Service al arrancar.
if (!builder.Configuration.GetValue<bool>("SkipDatabaseInitialization"))
{
    builder.Services.AddHostedService<AgentCatalogSeeder>();

    // Seed del catálogo de mediciones clínicas (unidades, métricas y rangos).
    builder.Services.AddHostedService<ClinicalMeasurementsSeeder>();

    // Seed de Biometría: mediciones clínicas (weight/height/waist/hip/wrist) y datos demográficos.
    builder.Services.AddHostedService<BiometriaSeeder>();

    // Seed de reglas de seguridad clínica para la generación de planes con IA.
    builder.Services.AddHostedService<ClinicalSafetyRulesSeeder>();

    // Seed del catálogo nutricional de Food AI (schema foodai, USDA FDC).
    builder.Services.AddHostedService<FoodAiNutritionSeeder>();

    // Seed de la plantilla por defecto del programa (83 días / 12 semanas,
    // program-coppaddresd-83-days — el programa inicial y principal de todos los pacientes).
    builder.Services.AddHostedService<ProgramProgressSeeder>();

    // Seed de rutinas de ejercicio base para el configurador de contenido del ERP.
    builder.Services.AddHostedService<ExerciseRoutineSeeder>();

    // Seed de desarrollo: inscribe masivamente a más de 20 pacientes en el programa
    // 83 días (program-coppaddresd-83-days), asigna planes nutricionales, rutinas de
    // ejercicio por día de semana y simula progreso histórico y XP en tiers realistas. Se registra DESPUÉS de
    // ProgramProgressSeeder y ExerciseRoutineSeeder.
    builder.Services.AddHostedService<DevProgramSeeder>();

    // Contenido por defecto de la plantilla (SPEC §4.4, P1): vincula podcast,
    // plan nutricional y rutina a weekly_day_templates SOLO donde hay NULL
    // (nunca pisa edición curada). Se registra DESPUÉS de DevProgramSeeder.
    builder.Services.AddHostedService<DevProgramContentSeeder>();

    // Seed de desarrollo del dashboard de Tests de Salud: pacientes evaluados
    // (con resultados de score y alertas) y pendientes por estado de EE. UU.
    // Solo en Development; en otros entornos no se registra.
    if (builder.Environment.IsDevelopment())
    {
        builder.Services.AddHostedService<HealthTestsDemoSeeder>();
    }

    // Catálogo base de plantillas de notificación de alertas (SPEC A13): bilingüe y
    // solo inserta las que faltan (por Code), por lo que se registra en todos los
    // entornos — producción incluida — sin sobrescribir plantillas editadas.
    builder.Services.AddHostedService<HealthTestNotificationTemplateSeeder>();

    // Backfill y reconciliación histórica de métricas CQRS (puebla rollups para datos existentes)
    builder.Services.AddHostedService(sp => sp.GetRequiredService<MetricsBackfillSeeder>());
}

// El servicio también se resuelve desde los endpoints de mantenimiento.
builder.Services.AddSingleton<MetricsBackfillSeeder>();

// Reconciliación nocturna de rachas (B12, T-28): job diario configurable vía
// Program:Reconciliation (Enabled/HourUtc); disparo manual en
// POST /program/maintenance/reconcile-streaks.
builder.Services.AddHostedService<ReconcileStreakHostedService>();

// Controles proactivos del programa (días 7/14/21/45/60/90):
// job periódico configurable vía Program:Controls (Enabled, TickMinutes,
// ventana local, plantillas). Push FCM + mensaje proactivo en el chat.
builder.Services.AddHostedService<ProgramControlHostedService>();
builder.Services.AddHostedService<ProgramAssignmentHostedService>();

// Health check de conectividad con PostgreSQL. AddDbContextCheck requiere el
// paquete Microsoft.Extensions.Diagnostics.HealthChecks.EntityFrameworkCore
// (no incluido en el shared framework de .NET 10), así que se usa un check
// propio con CanConnectAsync: sin dependencias NuGet adicionales.
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("database");
builder.Services.AddSwaggerGen(options =>
{
    Motor365Api.ConfigureMotor365OpenApi(options);
    options.SwaggerDoc(
        "v1",
        new OpenApiInfo
        {
            Title = "CoppAddresd API",
            Version = "v1",
            Description = "API principal de CoppAddresd",
        }
    );

    options.AddSecurityDefinition(
        "Bearer",
        new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "Bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "Ingrese el token JWT obtenido del Auth service",
        }
    );

    options.AddSecurityRequirement(
        new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = "Bearer",
                    },
                },
                Array.Empty<string>()
            },
        }
    );
});

// Modo migración (solo deploy): `dotnet CoppAddresd.Api.dll --migrate` aplica
// las migraciones pendientes del backend (public.__EFMigrationsHistory, incluye
// el seed de catálogos de AddServerCatalogSeeds) y termina sin arrancar la API.
// Lo usa el pipeline de deploy (deploy-backend.yml) con una one-off task de ECS
// dentro de la VPC: el runner de CI no alcanza el RDS privado, y el task def de
// la API ya trae la conexión (ConnectionStrings__DefaultConnection). Idempotente:
// EF omite las migraciones ya aplicadas.
if (args.Contains("--migrate"))
{
    var migrationHost = builder.Build();
    using var migrationScope = migrationHost.Services.CreateScope();
    var migrationDb = migrationScope.ServiceProvider.GetRequiredService<AppDbContext>();
    await migrationDb.Database.MigrateAsync();
    var whatsappDb = migrationScope.ServiceProvider.GetRequiredService<WhatsAppDbContext>();
    await whatsappDb.Database.MigrateAsync();
    Console.WriteLine("Migraciones del backend aplicadas correctamente");
    // Flush pendiente antes de terminar el proceso: con un file sink
    // configurado (Serilog:WriteTo) los logs de la migración no se pierden
    // en el tail del run del job de deploy.
    Log.CloseAndFlush();
    return;
}

var app = builder.Build();

app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.All });

app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<ExceptionHandlingMiddleware>();
app.UseWhen(context => context.Request.Path.StartsWithSegments("/v1"),
    branch => branch.UseMiddleware<Motor365Errors>());

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "CoppAddresd API v1");
        options.SwaggerEndpoint("/swagger/motor365/swagger.json", "Motor 365 v1");
    });
}

if (!app.Environment.IsDevelopment())
{
    app.UseWhen(context => context.Request.Path.Equals("/swagger/motor365/swagger.json"),
        branch => branch.UseSwagger());
    // El ALB de producción solo envía /api/v1/* a esta API, así que la ruta
    // /swagger/... nunca llega. Se publica el mismo documento bajo /api/v1.
    app.UseWhen(context => context.Request.Path.Equals("/api/v1/openapi/motor365.json"),
        branch => branch.UseSwagger(options => options.RouteTemplate = "api/v1/openapi/{documentName}.json"));
}

app.UseCors(ApplicationServiceExtensions.CorsPolicyName);
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<HealthTenantMiddleware>();
app.UseRateLimiter();
app.MapControllers();
app.MapHealthChecks("/health");

app.Run();

// Clase pública del entry point: requerida por WebApplicationFactory en los
// tests de integración de la API (B5, T-14/T-15).
public partial class Program;
