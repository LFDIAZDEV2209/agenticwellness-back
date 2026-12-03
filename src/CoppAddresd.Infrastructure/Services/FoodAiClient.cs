using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using CoppAddresd.Application.Common;
using CoppAddresd.Application.DTOs.FoodAi;
using CoppAddresd.Application.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Infrastructure.Services;

/// <summary>
/// Cliente HTTP del Food AI Service. El probe de salud nunca lanza: un fallo
/// de red, timeout o respuesta inválida se reporta como Unhealthy.
/// </summary>
public sealed class FoodAiClient : IFoodAiClient
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    private readonly ProviderPrivacySettings _privacy;
    private readonly HttpClient _httpClient;
    private readonly FoodAiSettings _settings;
    private readonly ILogger<FoodAiClient> _logger;

    public FoodAiClient(
        HttpClient httpClient,
        IOptions<FoodAiSettings> settings,
        ILogger<FoodAiClient> logger,
        IOptions<ProviderPrivacySettings>? privacy = null)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
        _privacy = privacy?.Value ?? new ProviderPrivacySettings();
        _httpClient.BaseAddress = new Uri(_settings.BaseUrl);
        _httpClient.Timeout = TimeSpan.FromSeconds(_settings.TimeoutSeconds);
    }

    public async Task<FoodAiHealthStatus> GetHealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(_settings.TimeoutSeconds));

            using var response = await _httpClient.GetAsync(_settings.HealthEndpoint, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return new FoodAiHealthStatus(false, $"HTTP {(int)response.StatusCode}");
            }

            var body = await response.Content.ReadFromJsonAsync<FoodAiHealthResponseJson>(
                cancellationToken: timeout.Token);
            return body is { Status: "healthy" }
                ? new FoodAiHealthStatus(true, body.Service)
                : new FoodAiHealthStatus(false, body?.Status ?? "respuesta inválida");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new FoodAiHealthStatus(false, "timeout");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Food AI Service no responde: {ErrorType}", ex.GetType().Name);
            return new FoodAiHealthStatus(false, ex.GetType().Name);
        }
    }

    public async Task<FoodAiAnalyzeResult> SendImageAsync(
        Guid analysisId,
        Stream image,
        string fileName,
        string contentType,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_privacy.BlockRemoteVision)
            throw new FoodAiException(503, FoodAiException.ImagePrivacyUnavailable);

        var mediaType = contentType.Split(';', 2)[0].Trim().ToLowerInvariant();
        var uploadName = mediaType switch
        {
            "image/jpeg" => "image.jpg",
            "image/png" => "image.png",
            "image/webp" => "image.webp",
            _ => "image",
        };

        using var form = new MultipartFormDataContent();
        var imageContent = new StreamContent(image);
        imageContent.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        form.Add(imageContent, "image", uploadName);
        // El contrato multipart conserva este campo con un UUID aleatorio de un solo env?o.
        form.Add(new StringContent(Guid.NewGuid().ToString()), "analysis_id");

        using var request = new HttpRequestMessage(HttpMethod.Post, _settings.AnalyzeEndpoint)
        {
            Content = form,
        };
        request.Options.Set(AiConsentSubject.Key, new("food"));
        using var response = await _httpClient.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new FoodAiException((int)response.StatusCode, "Food AI Service no pudo analizar la imagen.");

        try
        {
            var body = await response.Content.ReadFromJsonAsync<FoodAiAnalyzeResponseJson>(
                JsonOpts, cancellationToken: ct);
            if (body is null || string.IsNullOrWhiteSpace(body.AnalysisId))
                throw new FoodAiException(502, "Respuesta inv?lida del Food AI Service.");

            return new FoodAiAnalyzeResult(
                analysisId.ToString(),
                body.Status ?? "completed",
                body.ModelVersion ?? "unknown",
                body.SegModelVersion ?? "none",
                body.ClassifierVersion ?? "none",
                body.InferenceTimeMs ?? 0,
                (body.Foods ?? []).Select(food => new DetectedFoodDto(
                    RequireValue(food.Name),
                    food.Confidence,
                    new BoundingBoxDto(
                        food.BoundingBox?.X ?? 0, food.BoundingBox?.Y ?? 0,
                        food.BoundingBox?.Width ?? 0, food.BoundingBox?.Height ?? 0),
                    food.Segmentation is null
                        ? null
                        : new SegmentationDto(
                            RequireValue(food.Segmentation.Mask), food.Segmentation.AreaPixels),
                    food.Portion is null
                        ? null
                        : new PortionDto(
                            RequireValue(food.Portion.PortionSize),
                            food.Portion.EstimatedGrams,
                            food.Portion.MinGrams,
                            food.Portion.MaxGrams,
                            food.Portion.Confidence,
                            RequireValue(food.Portion.Method)),
                    NutritionQuery: food.NutritionQuery,
                    NameEn: food.NameEn,
                    EstimatedNutrients: food.EstimatedNutrients)).ToList(),
                body.Provider);
        }
        catch (JsonException)
        {
            throw new FoodAiException(502, "Respuesta inv?lida del Food AI Service.");
        }
    }

    private static string RequireValue(string? value) =>
        value ?? throw new FoodAiException(502, "Respuesta inválida del Food AI Service.");

    private sealed class FoodAiAnalyzeResponseJson
    {
        public string? Provider { get; set; }
        public string? AnalysisId { get; set; }
        public string? Status { get; set; }
        public string? ModelVersion { get; set; }
        public string? SegModelVersion { get; set; }
        public string? ClassifierVersion { get; set; }
        public int? InferenceTimeMs { get; set; }
        public List<DetectedFoodJson>? Foods { get; set; }
    }

    private sealed class DetectedFoodJson
    {
        public string? NutritionQuery { get; set; }
        public string? NameEn { get; set; }
        [JsonPropertyName("estimated_nutrients_per_100g")]
        public EstimatedNutrientsDto? EstimatedNutrients { get; set; }
        public string? Name { get; set; }
        public double Confidence { get; set; }
        public BoundingBoxJson? BoundingBox { get; set; }
        public SegmentationJson? Segmentation { get; set; }
        public PortionJson? Portion { get; set; }
    }

    private sealed class PortionJson
    {
        public string? PortionSize { get; set; }
        public int? EstimatedGrams { get; set; }
        public int? MinGrams { get; set; }
        public int? MaxGrams { get; set; }
        public double Confidence { get; set; }
        public string? Method { get; set; }
    }

    private sealed class SegmentationJson
    {
        public string? Mask { get; set; }
        public int AreaPixels { get; set; }
    }

    private sealed class BoundingBoxJson
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    private sealed class FoodAiHealthResponseJson
    {
        public string? Status { get; set; }
        public string? Service { get; set; }
    }
}
