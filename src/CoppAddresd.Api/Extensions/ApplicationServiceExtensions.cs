using CoppAddresd.Api.Controllers;
using System.Text;
using CoppAddresd.Api.Authorization;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Api.Context;
using CoppAddresd.Api.Handlers;
using CoppAddresd.Api.Security;
using CoppAddresd.Application.Common;
using CoppAddresd.Application.Common.Behaviors;
using CoppAddresd.Application.Features.FoodAi;
using CoppAddresd.Application.Features.Media;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Application.Services.ProgramProgress;
using CoppAddresd.Infrastructure.Extensions;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Services;
using FluentValidation;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

namespace CoppAddresd.Api.Extensions;

public static class ApplicationServiceExtensions
{
    /// <summary>
    /// Resuelve el BaseAddress de un cliente tipado tolerando hosts sin
    /// configuración (CI/tests sin appsettings): si la sección está vacía se
    /// usa el URL de desarrollo documentado del servicio, en lugar de lanzar
    /// UriFormatException dentro de la request. En producción el valor viene
    /// de appsettings/secrets y el fallback nunca aplica.
    /// </summary>
    public static Uri ResolveBaseUri(string configured, string devFallback) =>
        new Uri(string.IsNullOrWhiteSpace(configured) ? devFallback : configured);

    /// <summary>Default por entorno, override explícito y recarga del flag sin redeploy.</summary>
    public static IServiceCollection AddProgramAssignmentSettings(
        this IServiceCollection services,
        IConfiguration configuration,
        bool isDevelopment
    )
    {
        services
            .AddOptions<ProgramAssignmentSettings>()
            .Configure(o => o.Enabled = isDevelopment)
            .Bind(configuration.GetSection(ProgramAssignmentSettings.SectionName));
        return services;
    }

    public const string CorsPolicyName = "AllowAll";

    public static IServiceCollection AddCoppAddresdApplicationServices(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        services.AddVita(configuration);
        services.Configure<AiServiceSettings>(
            configuration.GetSection(AiServiceSettings.SectionName)
        );

        // Configuración de Firebase Cloud Messaging (pushes a dispositivos).
        services.Configure<FcmSettings>(configuration.GetSection(FcmSettings.SectionName));

        services.Configure<FoodAiSettings>(configuration.GetSection(FoodAiSettings.SectionName));
        services.Configure<ProviderPrivacySettings>(configuration.GetSection(ProviderPrivacySettings.SectionName));

        // Controles proactivos del programa (días 7/14/21/45/60/90):
        // configuración + proveedor de plantillas (v1 estáticas por
        // configuración; el proveedor con LLM futuro se enchufa detrás de la
        // misma interfaz sin tocar el scheduler) + notificador que reutiliza
        // SendPushNotificationCommand (FCM + inyección proactiva en el chat) +
        // job orquestador (lo consume ProgramControlHostedService).
        services.Configure<ProgramControlSettings>(
            configuration.GetSection(ProgramControlSettings.SectionName)
        );
        services.AddScoped<
            IProgramControlTemplateProvider,
            PredefinedProgramControlTemplateProvider
        >();
        services.AddScoped<IProgramControlNotifier, ProgramControlNotifier>();
        services.AddScoped<ProgramControlJob>();

        // Clave interna compartida con el microservicio de Telemedicina
        // (endpoints /api/v1/internal/telemedicine, header X-Internal-Key).
        services.Configure<TelemedicineServiceSettings>(
            configuration.GetSection(TelemedicineServiceSettings.SectionName)
        );

        // Canal "app/community" de las notificaciones de alertas de tests
        // (SPEC A13): cliente tipado hacia el endpoint interno de mensajería
        // del microservicio de Comunidad. La clave interna viaja por request
        // (header X-Internal-Key) desde CommunityMessageSender.
        services.Configure<CommunityServiceSettings>(
            configuration.GetSection(CommunityServiceSettings.SectionName)
        );
        services
            .AddHttpClient<ICommunityMessageSender, CommunityMessageSender>(
                (sp, client) =>
                {
                    var communitySettings = sp.GetRequiredService<
                        IOptions<CommunityServiceSettings>
                    >().Value;
                    client.BaseAddress = ResolveBaseUri(communitySettings.BaseUrl, "http://localhost:5200");
                    client.Timeout = TimeSpan.FromSeconds(communitySettings.TimeoutSeconds);
                }
            )
            .AddResiliencePolicy()
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();

        services.AddMediatR(cfg =>
        {
            cfg.RegisterServicesFromAssembly(
                typeof(CoppAddresd.Application.Features.Chat.ChatCommand).Assembly
            );
            cfg.AddOpenBehavior(typeof(ValidationBehavior<,>));
        });

        services.AddValidatorsFromAssembly(typeof(CreateMediaItemCommand).Assembly);
        services.AddScoped<CoppAddresd.Application.Features.Agents.AgentDocumentIndexer>();

        services
            .AddHttpClient<IAiServiceClient, AiServiceClient>()
            .RemoveAllLoggers()
            .AddResiliencePolicy()
            .AddHttpMessageHandler<AiConsentHttpHandler>()
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();

        services
            .AddHttpClient<IFoodAiClient, FoodAiClient>()
            .RemoveAllLoggers()
            .AddHttpMessageHandler<AiConsentHttpHandler>()
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();

        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.AddScoped<
            IProgramAssignmentNotifier,
            CoppAddresd.Application.Features.ProgramProgress.Assignment.ProgramAssignmentNotifier
        >();
        services.AddScoped<CoppAddresd.Application.Features.ProgramProgress.Assignment.ProgramAssignmentJob>();
        services.AddSingleton<CoppAddresd.Application.Features.ProgramProgress.Assignment.AssignmentEngine>();
        services.AddScoped<CoppAddresd.Application.Features.ProgramProgress.Assignment.ProgramNarrativeProcessor>();
        services.AddScoped<CoppAddresd.Application.Features.ProgramProgress.Assignment.ProgramNarrativeRecovery>();
        services.AddSingleton<IProgramNarrativeQueue, ProgramNarrativeQueue>();
        services.AddSingleton<ProgramNarrativeResilience>();
        services.AddHttpClient<CoppAddresd.Application.Features.Media.PodcastMetadata.IPodcastMetadataClient, PodcastMetadataClient>((sp, client) =>
            {
                var settings = sp.GetRequiredService<IOptions<AiServiceSettings>>().Value;
                client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 1, 25)); client.MaxResponseContentBufferSize = 65536;
            })
            .AddPolicyHandler((sp, _) => sp.GetRequiredService<ProgramNarrativeResilience>().Policy)
            .AddHttpMessageHandler<AiConsentHttpHandler>()
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();
        services.AddHttpClient<CoppAddresd.Application.Features.ProgramProgress.WeeklySuggestions.IWeeklySuggestionsClient, WeeklySuggestionsClient>((sp, client) =>
            {
                var settings = sp.GetRequiredService<IOptions<AiServiceSettings>>().Value;
                client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 1, 25)); client.MaxResponseContentBufferSize = 65536;
            })
            .AddPolicyHandler((sp, _) => sp.GetRequiredService<ProgramNarrativeResilience>().Policy)
            .AddHttpMessageHandler<AiConsentHttpHandler>()
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();
        services.AddHttpClient<CoppAddresd.Application.Features.ProgramProgress.PatientSummary.IPatientSummaryClient, PatientSummaryClient>((sp, client) =>
            {
                var settings = sp.GetRequiredService<IOptions<AiServiceSettings>>().Value;
                client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 1, 25));
                client.MaxResponseContentBufferSize = 65536;
            })
            .AddPolicyHandler((sp, _) => sp.GetRequiredService<ProgramNarrativeResilience>().Policy)
            .AddHttpMessageHandler<AiConsentHttpHandler>()
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();
        services.AddHttpClient<CoppAddresd.Application.Features.Nutrition.Commands.INutritionCycleSummaryClient, NutritionCycleSummaryClient>((sp, client) =>
            {
                var settings = sp.GetRequiredService<IOptions<AiServiceSettings>>().Value;
                client.BaseAddress = new Uri(settings.BaseUrl);
                client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 1, 25));
                client.MaxResponseContentBufferSize = 65536;
            })
            .AddPolicyHandler((sp, _) => sp.GetRequiredService<ProgramNarrativeResilience>().Policy)
            .AddHttpMessageHandler<AiConsentHttpHandler>()
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();
        services.AddHostedService<ProgramNarrativeWorker>();
        services
            .AddHttpClient<IProgramNarrativeClient, ProgramNarrativeClient>(
                (sp, client) =>
                {
                    var settings = sp.GetRequiredService<IOptions<AiServiceSettings>>().Value;
                    // Fallback al URL documentado del ai-service cuando el host no trae
                    // configuración (CI/tests sin appsettings): el cliente se construye
                    // de forma diferida y un BaseAddress vacío rompería la request.
                    var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl)
                        ? "http://localhost:8000"
                        : settings.BaseUrl;
                    client.BaseAddress = new Uri(baseUrl);
                    client.Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
                }
            )
            .AddPolicyHandler((sp, _) => sp.GetRequiredService<ProgramNarrativeResilience>().Policy)
            .AddHttpMessageHandler<AiConsentHttpHandler>()
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();

        services.AddScoped<IImageStorage, LocalImageStorage>();
        services.AddScoped<CoppAddresd.Application.Features.FoodAi.ImageFileValidator>();
        services.AddScoped<INutritionProvider, DatabaseNutritionProvider>();
        services.AddScoped<INutritionCalculator, NutritionCalculator>();
        services.AddScoped<IFoodAnalysisRepository, FoodAnalysisRepository>();

        services
            .AddHttpClient<IAgentRuntimeSyncService, AgentRuntimeSyncService>(
                (sp, client) =>
                {
                    var aiSettings = sp.GetRequiredService<IOptions<AiServiceSettings>>().Value;
                    client.BaseAddress = ResolveBaseUri(aiSettings.BaseUrl, "http://localhost:8000");
                    client.Timeout = TimeSpan.FromSeconds(aiSettings.TimeoutSeconds);
                }
            )
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();

        // FCM: mismo patrón que AiServiceClient (HttpClient tipado). El
        // cliente degrada a "disabled" sin credenciales, nunca lanza.
        services
            .AddHttpClient<IFcmClient, FcmClient>()
            .AddResiliencePolicy()
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();

        services
            .AddHttpClient<IAgentRuntimeSyncService, AgentRuntimeSyncService>(
                (sp, client) =>
                {
                    var aiSettings = sp.GetRequiredService<IOptions<AiServiceSettings>>().Value;
                    client.BaseAddress = ResolveBaseUri(aiSettings.BaseUrl, "http://localhost:8000");
                    client.Timeout = TimeSpan.FromSeconds(aiSettings.TimeoutSeconds);
                }
            )
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>();

        services
            .AddHttpClient<IAgentExecutionsQueryService, AgentExecutionsQueryService>(
                (sp, client) =>
                {
                    var aiSettings = sp.GetRequiredService<IOptions<AiServiceSettings>>().Value;
                    client.BaseAddress = ResolveBaseUri(aiSettings.BaseUrl, "http://localhost:8000");
                    client.Timeout = TimeSpan.FromSeconds(aiSettings.TimeoutSeconds);
                }
            )
            .AddHttpMessageHandler<CorrelationIdDelegatingHandler>()
            .AddTypedClient<IAgentExecutionsAuditQueryService, AgentExecutionsQueryService>();

        // Introspección de permisos scoped hacia el Auth Service.
        services.AddScoped<
            IProfessionalAccessProjectionRepository,
            CoppAddresd.Infrastructure.Repositories.ProfessionalAccessProjectionRepository
        >();
        services.AddHostedService<ErpAccessProjectionWorker>();
        services.AddHostedService<WelcomeEmailFinalizationWorker>();
        services.AddHttpClient<IErpAccessClient, ErpAccessClient>(
            (sp, client) =>
            {
                var settings = sp.GetRequiredService<IOptions<AuthServiceSettings>>().Value;
                client.BaseAddress = ResolveBaseUri(settings.BaseUrl, "http://localhost:8000");
                client.Timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
                client.DefaultRequestHeaders.Add("X-Internal-Key", settings.InternalApiKey);
            }
        );
        services.Configure<AuthServiceSettings>(
            configuration.GetSection(AuthServiceSettings.SectionName)
        );
        services
            .AddHttpClient<IScopedAuthorizationClient, ScopedAuthorizationClient>(
                (sp, client) =>
                {
                    var authSettings = sp.GetRequiredService<IOptions<AuthServiceSettings>>().Value;
                    client.BaseAddress = ResolveBaseUri(authSettings.BaseUrl, "http://localhost:5123");
                    client.Timeout = TimeSpan.FromSeconds(authSettings.TimeoutSeconds);
                    client.DefaultRequestHeaders.Add("X-Internal-Key", authSettings.InternalApiKey);
                }
            )
            .AddResiliencePolicy();

        services
            .AddHttpClient<IAuthInvitationsClient, AuthInvitationsClient>(
                (sp, client) =>
                {
                    var authSettings = sp.GetRequiredService<IOptions<AuthServiceSettings>>().Value;
                    client.BaseAddress = ResolveBaseUri(authSettings.BaseUrl, "http://localhost:5123");
                    client.Timeout = TimeSpan.FromSeconds(authSettings.TimeoutSeconds);
                    client.DefaultRequestHeaders.Add("X-Internal-Key", authSettings.InternalApiKey);
                }
            )
            .AddResiliencePolicy();

        services
            .AddHttpClient<IAuthScopedAssignmentsClient, AuthScopedAssignmentsClient>(
                (sp, client) =>
                {
                    var authSettings = sp.GetRequiredService<IOptions<AuthServiceSettings>>().Value;
                    client.BaseAddress = ResolveBaseUri(authSettings.BaseUrl, "http://localhost:5123");
                    client.Timeout = TimeSpan.FromSeconds(authSettings.TimeoutSeconds);
                    client.DefaultRequestHeaders.Add("X-Internal-Key", authSettings.InternalApiKey);
                }
            )
            .AddResiliencePolicy();

        services
            .AddHttpClient<IAuthUsersLookupClient, AuthUsersLookupClient>(
                (sp, client) =>
                {
                    var authSettings = sp.GetRequiredService<IOptions<AuthServiceSettings>>().Value;
                    client.BaseAddress = ResolveBaseUri(authSettings.BaseUrl, "http://localhost:5123");
                    client.Timeout = TimeSpan.FromSeconds(authSettings.TimeoutSeconds);
                    client.DefaultRequestHeaders.Add("X-Internal-Key", authSettings.InternalApiKey);
                }
            )
            .AddResiliencePolicy();

        services
            .AddHttpClient<IAuthUsersByRoleClient, AuthUsersByRoleClient>(
                (sp, client) =>
                {
                    var authSettings = sp.GetRequiredService<IOptions<AuthServiceSettings>>().Value;
                    client.BaseAddress = ResolveBaseUri(authSettings.BaseUrl, "http://localhost:5123");
                    client.Timeout = TimeSpan.FromSeconds(authSettings.TimeoutSeconds);
                    client.DefaultRequestHeaders.Add("X-Internal-Key", authSettings.InternalApiKey);
                }
            )
            .AddResiliencePolicy();

        // Consulta de roles por nombre (resolución del rol "Professional" para
        // la sincronización automática de scopes por clínica).
        services
            .AddHttpClient<IAuthRolesClient, AuthRolesClient>(
                (sp, client) =>
                {
                    var authSettings = sp.GetRequiredService<IOptions<AuthServiceSettings>>().Value;
                    client.BaseAddress = ResolveBaseUri(authSettings.BaseUrl, "http://localhost:5123");
                    client.Timeout = TimeSpan.FromSeconds(authSettings.TimeoutSeconds);
                    client.DefaultRequestHeaders.Add("X-Internal-Key", authSettings.InternalApiKey);
                }
            )
            .AddResiliencePolicy();

        services.AddScoped<ICurrentContext, CurrentContext>();
        services.AddScoped<IPatientScopeActor, PatientScopeActor>();
        services.AddScoped<CoppAddresd.Api.Security.FoodPhotoAccess>();

        // Resolución del actor del módulo SOS (change sos-panic-real): el
        // paciente se deriva SIEMPRE del JWT (claim patient_id o lookup por
        // app.patient_profiles.user_id); el staff se resuelve con su identidad
        // y el contexto activo (X-Clinic-Id / X-Organization-Id).
        services.AddScoped<ISosActorContext, SosActorContext>();

        // Resolución del actor del módulo Progreso del Programa (SPEC §6.14 y
        // PLAN OQ-1): paciente derivado del JWT (claim patient_id o lookup por
        // app.patient_profiles.user_id), memoizado por request.
        services.AddScoped<IProgramActorContext, ProgramActorContext>();

        return services;
    }

    public static IServiceCollection ConfigureCors(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        var origins =
            configuration["Cors:Origins"]
                ?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ?? ["http://localhost:3000", "http://localhost:5080"];

        services.AddCors(options =>
        {
            options.AddPolicy(
                CorsPolicyName,
                policy =>
                {
                    policy
                        .WithOrigins(origins)
                        .AllowCredentials()
                        .AllowAnyMethod()
                        .AllowAnyHeader()
                        // Headers no-simples que el navegador necesita leer en
                        // respuestas de la API: Retry-After del 429 de SOS
                        // (BUG-02 — cuenta atrás del rate-limit distribuido).
                        .WithExposedHeaders("Retry-After");
                }
            );
        });

        return services;
    }

    public static IServiceCollection ConfigureJwtAuthentication(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        var jwtSettings = configuration.GetSection("Jwt");
        var secret = jwtSettings["Secret"]!;
        var issuer = jwtSettings["Issuer"]!;

        // El `aud` del token es el código de la aplicación ("erp", "app").
        // Esta API sirve endpoints para ambas aplicaciones, por lo que acepta
        // todos los códigos conocidos; si no se configuran, se asume la lista
        // de aplicaciones actuales.
        var validAudiences =
            jwtSettings.GetSection("ValidAudiences").Get<string[]>() ?? ["erp", "app"];

        services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.RequireHttpsMetadata = false;
                options.SaveToken = true;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret)),
                    ValidateIssuer = true,
                    ValidIssuer = issuer,
                    ValidateAudience = true,
                    ValidAudiences = validAudiences,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                };
            });

        services.AddAuthorization();

        // Autorización por permisos (claims) con política por código de permiso:
        // [RequirePermission("Patients.View")] sin registrar cada política.
        services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();
        services.AddScoped<IAuthorizationHandler, PermissionHandler>();

        // Políticas de audiencia del módulo SOS (change sos-panic-real, D8):
        // activación/consulta/cancelación solo con JWT de la app móvil
        // (aud=app); atención solo con JWT del ERP (aud=erp). El catch-all
        // YARP del Gateway NO sustituye esta política: la aplica el API.
        services.AddScoped<IAuthorizationHandler, AudienceAuthorizationHandler>();
        services
            .AddAuthorizationBuilder()
            .AddPolicy(NutritionPolicies.Staff, NutritionPolicies.Configure)
            .AddPolicy(Motor365PlanController.PatientWritePolicy, p => p.RequireAuthenticatedUser().RequireClaim("aud", "app"))
            .AddPolicy(MyWellnessVitalsController.PatientPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new AudienceRequirement("app")))
            .AddPolicy(MyWellnessAssessmentsController.PatientPolicy, p => p.RequireAuthenticatedUser().AddRequirements(new AudienceRequirement("app")))
            .AddPolicy(
                SosPolicies.AppPatient,
                policy =>
                    policy
                        .RequireAuthenticatedUser()
                        .AddRequirements(new AudienceRequirement("app"))
            )
            .AddPolicy(
                SosPolicies.ErpStaff,
                policy =>
                    policy
                        .RequireAuthenticatedUser()
                        .AddRequirements(new AudienceRequirement("erp"))
            );

        return services;
    }
}
