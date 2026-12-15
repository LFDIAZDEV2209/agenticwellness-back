using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Infrastructure.Repositories;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Api.Security;
using CoppAddresd.Infrastructure.Services;
using StackExchange.Redis;
using CoppAddresd.Infrastructure.Cache;

namespace CoppAddresd.Api.Extensions;

public static class VitaServiceExtensions
{
    public static IServiceCollection AddVita(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<VitaPatientAccess>();
        if (configuration.GetValue<bool>("Vita:PilotEnabled"))
        {
            services.AddScoped<VitaPilot>();
            services.AddScoped<IPilotStore>(sp =>
            {
                var frames = new VitaPilotProtection(sp.GetRequiredService<
                    Microsoft.Extensions.Options.IOptionsMonitor<VitaCaptureSettings>>().CurrentValue.CaptureProposalSecret);
                return new VitaPilotStore(sp.GetRequiredService<IConnectionMultiplexer>(),
                    frames.Protect, frames.Unprotect);
            });
        }
        if (configuration.GetValue<bool>("Vita:ObservabilityEnabled"))
        {
            services.AddHttpClient(CoppAddresd.Api.BackgroundJobs.VitaVoiceEventSender.ClientName, (sp, client) =>
            {
                var settings = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CoppAddresd.Application.Common.AiServiceSettings>>().Value;
                client.BaseAddress = ApplicationServiceExtensions.ResolveBaseUri(settings.BaseUrl, "http://localhost:8000");
                client.Timeout = TimeSpan.FromSeconds(3);
            }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
                .RemoveAllLoggers();
            services.AddSingleton<CoppAddresd.Api.BackgroundJobs.VitaVoiceEventSender>();
            services.AddSingleton<IVitaVoiceEvents>(sp => sp.GetRequiredService<CoppAddresd.Api.BackgroundJobs.VitaVoiceEventSender>());
            services.AddHostedService(sp => sp.GetRequiredService<CoppAddresd.Api.BackgroundJobs.VitaVoiceEventSender>());
        }
        services.AddScoped<CoppAddresd.Application.Features.Chat.IVitaNudges, VitaNudges>();
        if (configuration.GetValue<bool>("Vita:VoiceFirstMessageEnabled"))
            services.AddScoped<CoppAddresd.Application.Features.Chat.VitaGreeting>();
        services.AddScoped<VitaMealEstimator>();
        services.AddScoped<IVitaMotorReader, VitaMotorReader>();
        services.AddScoped<IMotorDayCheckinReader, MotorDayCheckinReader>();
        services.AddScoped<IVitaAgentCatalogReader, VitaAgentCatalogReader>();
        services.AddScoped<IVitaClinicalReader, VitaClinicalReader>();
        services.AddScoped<IVitaExtendedReadStore, VitaExtendedReadStore>();
        services.AddScoped<IVitaDocumentLink, VitaDocumentLink>();
        services.AddScoped<IVitaAttachmentArchives, VitaAttachmentArchives>();
        services.AddHttpClient<IVitaAttachmentClient, VitaAttachmentClient>((sp, client) =>
        {
            var settings = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CoppAddresd.Application.Common.AiServiceSettings>>().Value;
            client.BaseAddress = ApplicationServiceExtensions.ResolveBaseUri(settings.BaseUrl, "http://localhost:8000");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddScoped<VitaDocumentIndexOutbox>();
        services.AddScoped<VitaDocumentTextReader>();
        services.AddScoped<VitaDocumentIndexProcessor>();
        services.AddHostedService<VitaDocumentIndexWorker>();

        // Vita proactiva (corte 1): decide el backend, redacta y protege el ai-service.
        // Kill switch VitaProactive:Enabled (apagado por defecto), flags por disparador y canal.
        services.Configure<CoppAddresd.Application.Features.VitaProactive.VitaProactiveSettings>(
            configuration.GetSection(CoppAddresd.Application.Features.VitaProactive.VitaProactiveSettings.SectionName));
        services.AddScoped<VitaProactiveRepository>();
        services.AddScoped<CoppAddresd.Application.Features.VitaProactive.IVitaProactiveRepository>(
            sp => sp.GetRequiredService<VitaProactiveRepository>());
        services.AddScoped<CoppAddresd.Application.Features.VitaProactive.IVitaProactiveEventQueue>(
            sp => sp.GetRequiredService<VitaProactiveRepository>());
        services.AddScoped<CoppAddresd.Application.Features.VitaProactive.IVitaProactiveSignalReader,
            CoppAddresd.Application.Features.VitaProactive.VitaProactiveSignalReader>();
        services.AddScoped<CoppAddresd.Application.Features.VitaProactive.VitaProactiveJob>();
        if (MedicationReminderTestScope.IsDemoOnly(configuration))
        {
            services.AddScoped<VitaNudges>();
            services.AddHostedService<CoppAddresd.Api.BackgroundJobs.VitaDemoNudgeService>();
        }
        else
            services.AddHostedService<CoppAddresd.Api.BackgroundJobs.VitaProactiveHostedService>();
        services.AddHttpClient<VitaDocumentIndexClient>((sp, client) =>
        {
            var settings = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CoppAddresd.Application.Common.AiServiceSettings>>().Value;
            client.BaseAddress = ApplicationServiceExtensions.ResolveBaseUri(settings.BaseUrl, "http://localhost:8000");
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddOptions<VitaTaskProtectionSettings>().Bind(configuration.GetSection("Vita"))
            .Validate(o => !o.TaskCompletionEnabled || VitaProposalTokens.DedicatedSecret(o.TaskProposalSecret,
                configuration["Jwt:Secret"], configuration["AiService:InternalApiKey"], configuration["Vita:VoiceServiceKey"]),
                "Las acciones Vita requieren TaskProposalSecret compartido, Base64 de 32 bytes, independiente de JWT/AI/voz.")
            .ValidateOnStart();
        services.AddScoped<IVitaProposalTokens>(sp => new VitaProposalTokens(sp.GetRequiredService<
            Microsoft.Extensions.Options.IOptionsMonitor<VitaTaskProtectionSettings>>().CurrentValue.TaskProposalSecret));
        services.AddOptions<VitaCaptureSettings>().Bind(configuration.GetSection("Vita"))
            .Validate(o => !o.CaptureEnabled || VitaProposalTokens.DedicatedSecret(o.CaptureProposalSecret,
                configuration["Jwt:Secret"], configuration["AiService:InternalApiKey"], configuration["Vita:VoiceServiceKey"],
                configuration["Vita:TaskProposalSecret"]),
                "La captura Vita requiere CaptureProposalSecret dedicado de 32 bytes en Base64.")
            .ValidateOnStart();
        services.AddScoped<IVitaCaptureProposalTokens>(sp => VitaProposalTokens.ForCapture(sp.GetRequiredService<
            Microsoft.Extensions.Options.IOptionsMonitor<VitaCaptureSettings>>().CurrentValue.CaptureProposalSecret));
        services.AddScoped<IVitaCaptureStore, VitaCaptureStore>();
        services.AddScoped<MedicationControlStore>();
        services.AddScoped(sp => (ProgramRepository)sp.GetRequiredService<IProgramRepository>());
        services.AddScoped<IVitaTaskWriter>(sp => (ProgramRepository)sp.GetRequiredService<IProgramRepository>());
        services.AddHttpClient("VitaVoice", (sp, client) =>
        {
            var settings = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CoppAddresd.Application.Common.AiServiceSettings>>().Value;
            client.BaseAddress = ApplicationServiceExtensions.ResolveBaseUri(settings.BaseUrl, "http://localhost:8000");
            client.Timeout = TimeSpan.FromSeconds(90);
        }).RedactLoggedHeaders(_ => true);
        services.AddHttpClient("VitaTapVoice", (sp, client) =>
        {
            var settings = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<
                CoppAddresd.Application.Common.AiServiceSettings>>().Value;
            client.BaseAddress = ApplicationServiceExtensions.ResolveBaseUri(settings.BaseUrl, "http://localhost:8000");
            client.Timeout = TimeSpan.FromSeconds(35);
            client.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        return services;
    }
}
