using System.Threading.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using CoppAddresd.Auth.Authorization;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Extensions;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Middleware;
using CoppAddresd.Auth.Security;
using CoppAddresd.Auth.Seeders;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using Serilog;
using Serilog.Events;

var builder = WebApplication.CreateBuilder(args);

// Structured logging (Serilog). Sinks come from the "Serilog" configuration
// section (appsettings.Development.json enables Console + rolling compact-JSON
// file sink "logs/auth-.log"). Enrich.FromLogContext exposes LogContext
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

ValidateConfiguration(builder.Configuration);

var legacyPatientIdentityEnabled = builder.Configuration.GetValue(AuthSettings.LegacyPatientIdentityEnabledKey, true);
builder.Services.AddControllers(options =>
    options.Conventions.Add(new LegacyPatientIdentityConvention(legacyPatientIdentityEnabled)));

// IP del cliente para el motor de protección OTP (misma fuente que el rate
// limiter global: HttpContext.Connection.RemoteIpAddress).
builder.Services.AddHttpContextAccessor();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc(
        "v1",
        new OpenApiInfo
        {
            Title = "CoppAddresd Auth API",
            Version = "v1",
            Description = "Microservicio de autenticación y autorización",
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
            Description = "Ingrese el token JWT",
        }
    );
});

builder.Services.AddAuthDatabase(builder.Configuration);
builder.Services.AddAuthIdentity();
builder.Services.AddAuthJwt(builder.Configuration);
builder.Services.AddAuthCors(builder.Configuration);

// Caché distribuida (Valkey) para catálogos de autorización: provider por
// Cache:Provider (Valkey|Memory|None), fail-open por operación. Ver
// docs/modules/cache/README.md.
builder.Services.AddAuthCache(builder.Configuration);

builder.Services.Configure<AuthSettings>(
    builder.Configuration.GetSection(AuthSettings.SectionName)
);
builder.Services.Configure<DevPatientSettings>(
    builder.Configuration.GetSection(DevPatientSettings.SectionName)
);
builder.Services.Configure<CommunityDemoSettings>(
    builder.Configuration.GetSection(CommunityDemoSettings.SectionName)
);
builder.Services.Configure<PatientAccountDemoSettings>(
    builder.Configuration.GetSection(PatientAccountDemoSettings.SectionName)
);
builder.Services.Configure<EmailSettings>(
    builder.Configuration.GetSection(EmailSettings.SectionName)
);
var emailProvider = builder.Configuration["Email:Provider"] ?? "Log";
var keyRingStore = builder.Configuration["DataProtection:Store"];
var useDatabaseKeyRing = string.Equals(keyRingStore, "Database", StringComparison.OrdinalIgnoreCase);
if (!useDatabaseKeyRing && !string.IsNullOrWhiteSpace(keyRingStore))
    throw new InvalidOperationException("DataProtection:Store solo admite Database o un valor vacío.");
var keyRingPath = builder.Configuration["DataProtection:KeyRingPath"];
var hasFileKeyRing = !string.IsNullOrWhiteSpace(keyRingPath)
    && Path.IsPathFullyQualified(keyRingPath)
    && Directory.Exists(keyRingPath);
var hasPersistentKeyRing = useDatabaseKeyRing || hasFileKeyRing;
var productionPaidProtection = builder.Environment.IsProduction()
    && builder.Configuration.GetValue<bool>("PaidActivationDemo:ProductionTestEnabled")
    ? PaidActivationProductionKeyRing.TryOpen(builder.Configuration["PaidActivationDemo:ProductionKeyXml"])
    : null;
var whop = WhopSettings.Read(builder.Configuration, builder.Environment);
var paidActivationDemo = PaidActivationDemoSettings.Read(
    builder.Configuration, builder.Environment, emailProvider,
    builder.Environment.IsProduction() ? productionPaidProtection is not null : hasPersistentKeyRing,
    whop.IsConfigured);
if (whop.IsConfigured && paidActivationDemo.WebOrigin is null)
    throw new InvalidOperationException("Whop requiere la activación por correo: revisa PaidActivationDemo y Email.");
builder.Services.AddSingleton(whop);
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddHttpClient<WhopClient>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
    client.BaseAddress = whop.BaseAddress;
    client.DefaultRequestHeaders.Authorization = new("Bearer", whop.ApiKey);
    client.DefaultRequestHeaders.Add("Api-Version-Date", WhopSettings.ApiVersion);
});
builder.Services.AddScoped<PaidOrderService>();
builder.Services.AddScoped<WhopWebhookInbox>();
builder.Services.AddScoped<WhopSyncService>();
if (whop.IsConfigured)
    builder.Services.AddHostedService<WhopSyncWorker>();
builder.Services.AddSingleton(paidActivationDemo);
builder.Services.AddSingleton(sp => new PaidActivationLinks(
    productionPaidProtection ?? sp.GetRequiredService<IDataProtectionProvider>(), paidActivationDemo));
builder.Services.AddScoped<PaidActivationService>();
builder.Services.AddSingleton<CoppAddresd.Auth.Controllers.PaidCheckoutEmailThrottle>();
builder.Services.AddScoped<PaidMembershipDemoService>();
builder.Services.AddScoped<PaidSubscriptionTraceService>();
builder.Services.AddScoped<PaidActivationSignupService>();
if (paidActivationDemo.WebOrigin is not null)
    builder.Services.AddHostedService<PaidActivationEmailWorker>();
var sesActivation = SesEmailSender.ReadActivationConfiguration(builder.Configuration);
if (sesActivation is not null)
    SesEmailSender.AddActivationServices(builder.Services, sesActivation);
var sesReset = SesEmailSender.ReadConfiguration(builder.Configuration);
var passwordResetDestination = PasswordResetEmailLink.GetPublicDestination(
    builder.Configuration["Email:PasswordResetUrl"]
);
var hasProductionResetDelivery = sesReset is not null ||
    (emailProvider.Equals("Smtp", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(builder.Configuration["Email:SmtpHost"]));
if ((!builder.Environment.IsDevelopment() || sesReset is not null)
    && (!hasPersistentKeyRing || !hasProductionResetDelivery))
{
    passwordResetDestination = null;
}
if (!legacyPatientIdentityEnabled && passwordResetDestination is null)
{
    throw new InvalidOperationException(
        "Auth:LegacyPatientIdentityEnabled=false requiere la recuperación por enlace habilitada. "
        + "Verifica Email:PasswordResetUrl, el transporte y DataProtection:Store=Database o DataProtection:KeyRingPath.");
}
if (sesReset is not null && passwordResetDestination is null)
    throw new InvalidOperationException("Email:PasswordResetTransport=Ses requiere Email:PasswordResetUrl y un anillo de claves persistente.");
if (useDatabaseKeyRing)
{
    builder.Services.AddDataProtection()
        .SetApplicationName("CoppAddresd.Auth")
        .PersistKeysToDbContext<AuthDbContext>();
}
else if ((passwordResetDestination is not null || paidActivationDemo.WebOrigin is not null && !paidActivationDemo.IsProductionTest)
    && hasFileKeyRing)
{
    builder.Services.AddDataProtection()
        .SetApplicationName("CoppAddresd.Auth")
        .PersistKeysToFileSystem(new DirectoryInfo(keyRingPath!));
}
builder.Services.AddSingleton(new PasswordResetEmailQueue(passwordResetDestination));
if (sesReset is not null)
{
    SesEmailSender.AddServices(builder.Services, sesReset);
    builder.Services.AddScoped(sp => ActivatorUtilities.CreateInstance<EmailPasswordResetService>(sp,
        sp.GetRequiredService<SesEmailSender>()));
}
else
{
    builder.Services.AddScoped<EmailPasswordResetService>();
}
if (passwordResetDestination is not null)
    builder.Services.AddHostedService<PasswordResetEmailWorker>();

builder.Services.Configure<TwilioSettings>(
    builder.Configuration.GetSection(TwilioSettings.SectionName)
);
builder.Services.Configure<OtpSecuritySettings>(
    builder.Configuration.GetSection(OtpSecuritySettings.SectionName)
);

// Cliente Twilio (Singleton, stateless-safe). Autenticación por API Key
// (ApiKeySid + ApiKeySecret, Basic Auth sobre el SDK) — nunca el Auth Token
// maestro. Las llamadas reales solo ocurren si IsEnabled y siempre vía
// TwilioOtpService (que valida configuración antes de contactar al proveedor).
builder.Services.AddSingleton<Twilio.Clients.ITwilioRestClient>(serviceProvider =>
{
    var twilio = serviceProvider.GetRequiredService<IOptions<TwilioSettings>>().Value;
    return new Twilio.Clients.TwilioRestClient(
        twilio.ApiKeySid,
        twilio.ApiKeySecret,
        twilio.AccountSid,
        region: null,
        httpClient: new Twilio.Http.SystemNetHttpClient(new HttpClient()),
        edge: null
    );
});

builder.Services.AddScoped<ITwilioOtpService, TwilioOtpService>();

// Motor de protección OTP en memoria: Singleton porque mantiene contadores y
// estado compartidos entre solicitudes dentro de la misma instancia (Scoped
// daría a cada request su propio estado, inútil para rate limiting).
builder.Services.AddSingleton<IOtpProtectionService, OtpProtectionService>();

builder.Services.AddHostedService<CoppAddresd.Auth.Services.AccountPurgeService>();
builder.Services.Configure<CoppAddresd.Auth.Configuration.AccountDeletionSettings>(
    builder.Configuration.GetSection(CoppAddresd.Auth.Configuration.AccountDeletionSettings.SectionName));
builder.Services.AddScoped<CoppAddresd.Auth.Services.IAccountDeletionSessionService, CoppAddresd.Auth.Services.AccountDeletionSessionService>();
builder.Services.AddScoped<PrivacyRequestService>();
builder.Services.AddScoped<PrivacyDeletionService>();
builder.Services.AddScoped<PrivacyDeletionCoverageService>();
builder.Services.AddScoped<PrivacyDownloadService>();
builder.Services.AddScoped<PrivacyFulfillmentService>();
builder.Services.AddHostedService<PrivacyArtifactExpiryService>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IOtpService, OtpService>();
builder.Services.AddScoped<PasswordRecoveryService>();
builder.Services.AddScoped<IPatientLookupService, PatientLookupService>();
builder.Services.AddScoped<IPatientAccessGuard, PatientAccessGuard>();
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IRoleService, RoleService>();
builder.Services.AddScoped<IPermissionService, PermissionService>();
builder.Services.AddScoped<IScopedPermissionService, ScopedPermissionService>();
builder.Services.AddScoped<IInvitationService, InvitationService>();
builder.Services.AddScoped<WelcomeEmailDispatcher>();
builder.Services.AddHostedService<WelcomeEmailWorker>();
builder.Services.AddScoped<IDemoPatientSeedService, DemoPatientSeedService>();
builder.Services.AddScoped<IUserPreferenceService, UserPreferenceService>();
builder.Services.AddScoped<
    CoppAddresd.Auth.Avatar.Application.IAvatarPreferenceStore,
    CoppAddresd.Auth.Infrastructure.Avatar.AvatarPreferenceStore
>();
builder.Services.AddScoped<CoppAddresd.Auth.Avatar.Application.AvatarConfigurationUseCases>();
builder.Services.AddScoped<ITokenInvalidationService, TokenInvalidationService>();

// Cualificado: existe Microsoft.AspNetCore.Identity.SecurityStampValidator con el mismo nombre.
builder.Services.AddScoped<
    CoppAddresd.Auth.Security.ISecurityStampValidator,
    CoppAddresd.Auth.Security.SecurityStampValidator
>();

// Correos transaccionales: "Log" en dev (imprime en el logger), "Smtp" en prod.
var sesGeneral = SesEmailSender.ReadGeneralConfiguration(builder.Configuration);
if (sesGeneral is not null)
{
    SesEmailSender.AddGeneralServices(builder.Services, sesGeneral);
}
else if (emailProvider.Equals("Smtp", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();
}
else
{
    builder.Services.AddScoped<IEmailSender, LogEmailSender>();
}

builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
builder.Services.AddScoped<IAuthorizationHandler, PermissionHandler>();
builder.Services.AddScoped<IAuthorizationHandler, ErpAudienceHandler>();

// REQ-AUDIT-03: los endpoints de administración ERP (Users/Roles/Permissions)
// exigen aud == "erp". Un token "app" (sin stamp check) no puede invocarlos.
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(
        ErpAudienceRequirement.PolicyName,
        policy => policy.AddRequirements(new ErpAudienceRequirement())
    );
});

builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("paid-checkout-availability", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    options.AddPolicy("paid-orders", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    options.AddPolicy("paid-public-demo", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    options.AddPolicy("paid-checkout-email", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
        }));

    options.AddPolicy(
        "auth",
        httpContext =>
            RateLimitPartition.GetFixedWindowLimiter(
                httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 100,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 10,
                }
            )
    );

    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        await context.HttpContext.Response.WriteAsync(
            "{\"message\":\"Demasiadas peticiones. Intenta más tarde.\"}",
            cancellationToken
        );
    };
});

builder
    .Services.AddHealthChecks()
    .AddNpgSql(builder.Configuration.GetConnectionString("DefaultConnection")!, name: "postgresql");

var app = builder.Build();

if ((app.Environment.IsStaging() || app.Environment.IsProduction()
        && builder.Configuration.GetValue<bool>("PaidActivationDemo:ProductionTestEnabled"))
    && builder.Configuration.GetValue<bool>("PaidActivationDemo:Enabled") && paidActivationDemo.WebOrigin is null)
    app.Logger.LogWarning("La activación de prueba está deshabilitada. Revisa el origen HTTPS, SMTP con TLS, los destinatarios de prueba y el anillo de claves persistente.");

if (args.Contains("--enroll-erp-mfa"))
{
    using var scope = app.Services.CreateScope();
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    if (!Guid.TryParse(Environment.GetEnvironmentVariable("AUTH_ERP_MFA_USER_ID"), out var userId)
        || await users.FindByIdAsync(userId.ToString()) is not { IsActive: true } user)
        throw new InvalidOperationException("Indica un usuario activo en AUTH_ERP_MFA_USER_ID.");

    var output = Environment.GetEnvironmentVariable("AUTH_ERP_MFA_KEY_FILE")
        ?? throw new InvalidOperationException("Indica un archivo privado en AUTH_ERP_MFA_KEY_FILE.");
    await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
    if (!(await users.ResetAuthenticatorKeyAsync(user)).Succeeded
        || !(await users.SetTwoFactorEnabledAsync(user, true)).Succeeded
        || !(await users.UpdateSecurityStampAsync(user)).Succeeded)
        throw new InvalidOperationException("Identity no pudo completar el enrolamiento MFA.");

    await using var writer = new StreamWriter(file);
    await writer.WriteLineAsync(await users.GetAuthenticatorKeyAsync(user));
    return;
}


if (useDatabaseKeyRing)
    await AuthDatabaseKeyRing.InitializeAsync(
        builder.Configuration.GetConnectionString("DefaultConnection")!,
        app.Services, InitializeDatabaseAsync, app.Lifetime.ApplicationStopping);
else
    await InitializeDatabaseAsync();

async Task InitializeDatabaseAsync()
{
    // Actualización de binarios sobre una BD ya preparada, sin migraciones ni seeders.
    if (builder.Configuration.GetValue<bool>("SkipDatabaseInitialization"))
        return;

    using (var scope = app.Services.CreateScope())
    {
        var services = scope.ServiceProvider;
        var dbContext = services.GetRequiredService<AuthDbContext>();
        var logger = services.GetRequiredService<ILogger<Program>>();

        // Recoloca el historial desde public."__EFMigrationsHistory" (compartido
        // con el backend) hacia auth.__ef_migrations_history. Sin esto, en bases
        // ya migradas EF reintenta InitialCreate y falla con 42P07.
        await AuthMigrationHistoryRelocator.RelocateAsync(dbContext, logger);

        await dbContext.Database.MigrateAsync();

        await PermissionSeeder.SeedAsync(dbContext, logger);

        // Permisos del módulo Program Progress (Program.*). Debe correr ANTES de
        // AdminSeeder para que el rol Admin reciba los 5 códigos por convención
        // (AdminSeeder asigna todos los permisos existentes al rol Admin).
        await ProgramProgressPermissionsSeeder.SeedAsync(dbContext, logger);

        // Permisos del módulo Tests de Salud (HealthTests.*). Idem: antes de
        // AdminSeeder para que el rol Admin reciba los códigos por convención.
        await HealthTestsPermissionsSeeder.SeedAsync(dbContext, logger);

        // Permiso del módulo SOS real (Sos.Alerts.Manage). Idem: antes de
        // AdminSeeder para que el rol Admin reciba el código por convención.
        await SosPermissionsSeeder.SeedAsync(dbContext, logger);

        // Permisos del módulo de medios (Media.*, change erp-program-content-
        // admin). Idem: antes de AdminSeeder para que el rol Admin reciba el
        // conjunto completo Media.* por convención.
        await MediaPermissionsSeeder.SeedAsync(dbContext, logger);
        await MedicationPermissionsSeeder.SeedAsync(dbContext, logger);

        var userManager = services.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = services.GetRequiredService<RoleManager<ApplicationRole>>();
        var authSettings = services
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<AuthSettings>>()
            .Value;
        var devPatientSettings = services
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<DevPatientSettings>>()
            .Value;
        var communityDemoSettings = services
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<CommunityDemoSettings>>()
            .Value;
        var patientAccountDemoSettings = services
            .GetRequiredService<Microsoft.Extensions.Options.IOptions<PatientAccountDemoSettings>>()
            .Value;

        await AdminSeeder.SeedAsync(dbContext, userManager, roleManager, authSettings, logger);
        await ApplicationSeeder.SeedAsync(dbContext, userManager, authSettings.AdminEmail, logger);
        await DevPatientSeeder.SeedAsync(dbContext, userManager, devPatientSettings, logger);
        await CommunityDemoSeeder.SeedAsync(dbContext, userManager, communityDemoSettings, logger);
        await PatientAccountDemoSeeder.SeedAsync(
            dbContext,
            userManager,
            patientAccountDemoSettings,
            logger
        );
        await RoleSeeder.SeedAsync(dbContext, logger);
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "CoppAddresd Auth API v1");
    });
}

// Correlation ID primero: el exception handler y todos los logs del request
// (console y file sink) llevan el CorrelationId en el LogContext.
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseMiddleware<GlobalExceptionHandlerMiddleware>();
app.UseCors();
app.UseHttpsRedirection();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    if (context.User.IsInRole("Auditor")
        && !context.Request.Path.Equals("/api/auth/logout", StringComparison.OrdinalIgnoreCase)
        && !context.Request.Path.Equals("/api/auth/refresh", StringComparison.OrdinalIgnoreCase)
        && !HttpMethods.IsGet(context.Request.Method)
        && !HttpMethods.IsHead(context.Request.Method) && !HttpMethods.IsOptions(context.Request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    await next(context);
});
app.MapControllers();
app.MapHealthChecks("/health");

app.Run();

static void ValidateConfiguration(IConfiguration configuration)
{
    var jwtSecret = configuration["Jwt:Secret"];
    if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
    {
        throw new InvalidOperationException("Jwt:Secret must be at least 32 characters long");
    }

    var connectionString = configuration.GetConnectionString("DefaultConnection");
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException("ConnectionStrings:DefaultConnection is required");
    }

    // Twilio solo es obligatorio cuando está habilitado: Development puede
    // arrancar sin credenciales (IsEnabled = false en appsettings). Cuando se
    // habilita, las cuatro propiedades son obligatorias para no llegar a
    // runtime con configuración incompleta.
    var twilio = new TwilioSettings();
    configuration.GetSection(TwilioSettings.SectionName).Bind(twilio);

    if (twilio.IsEnabled)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(twilio.AccountSid))
            missing.Add("AccountSid");
        if (string.IsNullOrWhiteSpace(twilio.ApiKeySid))
            missing.Add("ApiKeySid");
        if (string.IsNullOrWhiteSpace(twilio.ApiKeySecret))
            missing.Add("ApiKeySecret");
        if (string.IsNullOrWhiteSpace(twilio.VerifyServiceSid))
            missing.Add("VerifyServiceSid");

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Twilio está habilitado (Twilio:IsEnabled) pero faltan las credenciales: "
                    + $"{string.Join(", ", missing)}. Configúralas (appsettings o variables de "
                    + "entorno TWILIO__*) o deshabilita Twilio."
            );
        }
    }

    // Validación básica de los límites de seguridad del flujo OTP. Solo se
    // comprueban invariantes estructurales (mayor que cero / no negativo); el
    // mecanismo de protección aún no está implementado.
    var otpSecurity = new OtpSecuritySettings();
    configuration.GetSection(OtpSecuritySettings.SectionName).Bind(otpSecurity);

    RequirePositive(otpSecurity.SendPerIpPerMinute, nameof(OtpSecuritySettings.SendPerIpPerMinute));
    RequirePositive(otpSecurity.SendPerIpPerHour, nameof(OtpSecuritySettings.SendPerIpPerHour));
    RequirePositive(
        otpSecurity.SendPerPhonePerMinute,
        nameof(OtpSecuritySettings.SendPerPhonePerMinute)
    );
    RequirePositive(
        otpSecurity.SendPerPhonePerHour,
        nameof(OtpSecuritySettings.SendPerPhonePerHour)
    );
    RequirePositive(otpSecurity.SendPerPhonePerDay, nameof(OtpSecuritySettings.SendPerPhonePerDay));
    RequireNonNegative(
        otpSecurity.SendPhoneCooldownSeconds,
        nameof(OtpSecuritySettings.SendPhoneCooldownSeconds)
    );
    RequirePositive(
        otpSecurity.SendPerDocumentPerHour,
        nameof(OtpSecuritySettings.SendPerDocumentPerHour)
    );
    RequirePositive(
        otpSecurity.VerifyPerIpPerMinute,
        nameof(OtpSecuritySettings.VerifyPerIpPerMinute)
    );
    RequirePositive(
        otpSecurity.VerifyPerPhoneWindowMinutes,
        nameof(OtpSecuritySettings.VerifyPerPhoneWindowMinutes)
    );
    RequirePositive(
        otpSecurity.VerifyPerPhoneLimit,
        nameof(OtpSecuritySettings.VerifyPerPhoneLimit)
    );
    RequirePositive(
        otpSecurity.VerifyPhoneMaxFailedAttempts,
        nameof(OtpSecuritySettings.VerifyPhoneMaxFailedAttempts)
    );
    RequireNonNegative(
        otpSecurity.VerifyPhoneLockoutSeconds,
        nameof(OtpSecuritySettings.VerifyPhoneLockoutSeconds)
    );

    static void RequirePositive(int value, string propertyName)
    {
        if (value <= 0)
        {
            throw new InvalidOperationException(
                $"OtpSecurity:{propertyName} debe ser mayor que 0 (valor actual: {value})."
            );
        }
    }

    static void RequireNonNegative(int value, string propertyName)
    {
        if (value < 0)
        {
            throw new InvalidOperationException(
                $"OtpSecurity:{propertyName} no puede ser negativo (valor actual: {value})."
            );
        }
    }
}
