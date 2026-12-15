using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using CoppAddresd.Application.Common;
using CoppAddresd.Application.Features.Agents.Vita;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Api.BackgroundJobs;

/// <summary>
/// Envía a AI las etapas de voz fuera de la petición del paciente. Con AI caída o lenta se pierden
/// eventos; el turno no se entera.
/// </summary>
internal sealed partial class VitaVoiceEventSender(IHttpClientFactory clients, IOptions<AiServiceSettings> ai,
    IConfiguration configuration, ILogger<VitaVoiceEventSender> logger) : BackgroundService, IVitaVoiceEvents
{
    public const string ClientName = "VitaVoiceEvents";
    private const int Capacity = 512;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly Channel<VitaVoiceEventBatch> _pending = Channel.CreateBounded<VitaVoiceEventBatch>(
        new BoundedChannelOptions(Capacity) { SingleReader = true });

    public void Emit(VitaVoiceEventBatch batch) => _pending.Writer.TryWrite(batch);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // AI rechaza el lote entero si la versión no es un commit o un número.
        var release = configuration["Vita:Release"];
        if (release is not null && !Release().IsMatch(release)) release = null;
        await foreach (var batch in _pending.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/vita/observability/events")
                {
                    Content = JsonContent.Create(new
                    {
                        batch.Source, batch.SessionToken, batch.SessionId, batch.UserId, batch.ProviderTurn,
                        Release = release, batch.Events
                    }, options: Json)
                };
                request.Headers.TryAddWithoutValidation("X-Internal-Key", ai.Value.InternalApiKey);
                using var response = await clients.CreateClient(ClientName).SendAsync(request, stoppingToken);
                if (!response.IsSuccessStatusCode)
                    logger.LogWarning("Eventos de voz no guardados ({StatusCode})", (int)response.StatusCode);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning("Eventos de voz no enviados ({ErrorType})", ex.GetType().Name);
            }
        }
    }

    [GeneratedRegex(@"^(?:[0-9a-f]{7,40}|\d{1,4}(?:\.\d{1,6}){1,3}(?:\+\d{1,8})?)\z")]
    private static partial Regex Release();
}
