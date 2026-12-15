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
    // Nunca verifica: AI guarda el evento sin sesión.
    private const string NoSession = "invalid";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly Channel<VitaVoiceEventBatch> _pending = Channel.CreateBounded<VitaVoiceEventBatch>(
        new BoundedChannelOptions(Capacity) { SingleReader = true });

    private int _lost;
    private VitaVoiceEvent? _report;

    public void Emit(VitaVoiceEventBatch batch)
    {
        if (!_pending.Writer.TryWrite(batch)) Interlocked.Add(ref _lost, batch.Events.Count);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // AI rechaza el lote entero si la versión no es un commit o un número.
        var release = configuration["Vita:Release"];
        if (release is not null && !Release().IsMatch(release)) release = null;
        await foreach (var batch in _pending.Reader.ReadAllAsync(stoppingToken))
        {
            if (await SendAsync(batch, release, stoppingToken)) await ReportLostAsync(release, stoppingToken);
            else Interlocked.Add(ref _lost, batch.Events.Count);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        // Lo que queda en memoria muere con la instancia: solo el log lo puede contar.
        var lost = _lost + (_report?.Amount ?? 0);
        while (_pending.Reader.TryRead(out var batch)) lost += batch.Events.Count;
        if (lost > 0) logger.LogWarning("Eventos de voz perdidos al parar {Lost}", lost);
    }

    /// <summary>
    /// Cuenta a AI lo perdido cuando vuelve a responder. Conserva el identificador hasta que AI lo
    /// acepta, para no contarlo dos veces si la respuesta se pierde.
    /// </summary>
    private async Task ReportLostAsync(string? release, CancellationToken ct)
    {
        if (_report is null)
        {
            var lost = Interlocked.Exchange(ref _lost, 0);
            if (lost == 0) return;
            _report = VitaVoiceEvent.New("capture", "lost") with { Amount = Math.Min(lost, 1_000_000) };
        }
        if (await SendAsync(new("api", [_report], SessionToken: NoSession), release, ct)) _report = null;
    }

    private async Task<bool> SendAsync(VitaVoiceEventBatch batch, string? release, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/vita/observability/events")
            {
                Content = JsonContent.Create(new
                {
                    batch.Source, batch.SessionToken, batch.SessionId, batch.UserId, batch.ProviderTurn,
                    Release = batch.Source == "app" ? batch.Release : release, batch.Events
                }, options: Json)
            };
            request.Headers.TryAddWithoutValidation("X-Internal-Key", ai.Value.InternalApiKey);
            using var response = await clients.CreateClient(ClientName).SendAsync(request, ct);
            // 404: sesión ajena o vencida, o AI con la ingesta apagada. No es una pérdida.
            if (response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotFound) return true;
            logger.LogWarning("Eventos de voz no guardados ({StatusCode})", (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWarning("Eventos de voz no enviados ({ErrorType})", ex.GetType().Name);
        }
        return false;
    }

    [GeneratedRegex("^" + VitaVoiceEventBatch.ReleasePattern + @"\z")]
    private static partial Regex Release();
}
