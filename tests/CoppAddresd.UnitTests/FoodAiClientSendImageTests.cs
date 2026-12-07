using System.Net;
using System.Text.Json;
using CoppAddresd.Application.Common;
using CoppAddresd.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CoppAddresd.UnitTests;

public sealed class FoodAiClientSendImageTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task SendImageAsync_SendsPhotoWithNeutralMultipartMetadata(bool? configuredBlock)
    {
        var sentIds = new List<Guid>();
        var analysisId = Guid.NewGuid();
        var pixels = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        using var transport = new StubTransport(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/analyze", request.RequestUri!.AbsolutePath);
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            var parts = form.ToDictionary(part => part.Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.Equal("image.png", parts["image"].Headers.ContentDisposition!.FileName!.Trim('"'));
            Assert.Equal("image/png", parts["image"].Headers.ContentType!.ToString());
            Assert.Equal(pixels, await parts["image"].ReadAsByteArrayAsync(ct));
            var sentId = Guid.Parse(await parts["analysis_id"].ReadAsStringAsync(ct));
            Assert.NotEqual(analysisId, sentId);
            Assert.DoesNotContain(sentId, sentIds);
            sentIds.Add(sentId);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    analysis_id = sentId,
                    provider = "local",
                    foods = new[] { new { name = "arroz", name_en = "rice", confidence = 0.91 } },
                })),
            };
        });
        using var http = new HttpClient(transport);
        var client = CreateClient(http, configuredBlock);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var image = new MemoryStream(pixels);
            var result = await client.SendImageAsync(
                analysisId, image, "Lucia Perez - ACC-42759.png",
                "image/png; name=identifying-name.png");

            Assert.Equal(analysisId.ToString(), result.AnalysisId);
            Assert.Equal("rice", Assert.Single(result.Foods).NameEn);
            Assert.Equal("local", result.Provider);
        }

        Assert.Equal(2, sentIds.Count);
    }

    [Fact]
    public async Task SendImageAsync_ParsesDetectionsVersionsAndBilingualFields()
    {
        using var transport = new StubTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"analysis_id":"3f3f0f0f-1111-2222-3333-444444444444","status":"completed","model_version":"food-detector-v1","inference_time_ms":182,"classifier_version":"detector-based-v1","seg_model_version":"food-segmenter-v1","provider":"llm","foods":[{"name":"Arroz con pollo","name_en":"Chicken and rice","nutrition_query":"chicken rice cooked","estimated_nutrients_per_100g":{"calories":150,"protein_g":10,"carbs_g":20,"fat_g":3,"fiber_g":1},"confidence":0.94,"bounding_box":{"x":120,"y":80,"width":300,"height":180},"segmentation":{"mask":"aGVsbG8=","area_pixels":52341},"portion":{"portion_size":"medium","estimated_grams":118,"min_grams":94,"max_grams":142,"confidence":0.55,"method":"basic_reference"}},{"name":"banana","confidence":0.61,"bounding_box":{"x":30,"y":400,"width":90,"height":140}}]}"""),
        }));
        using var http = new HttpClient(transport);
        var analysisId = Guid.NewGuid();

        var result = await CreateClient(http).SendImageAsync(
            analysisId, new MemoryStream([1, 2, 3]), "plato.png", "image/png");

        Assert.Equal(analysisId.ToString(), result.AnalysisId);
        Assert.Equal("completed", result.Status);
        Assert.Equal("food-detector-v1", result.ModelVersion);
        Assert.Equal(182, result.InferenceTimeMs);
        Assert.Equal("food-segmenter-v1", result.SegModelVersion);
        Assert.Equal("detector-based-v1", result.ClassifierVersion);
        Assert.Equal("llm", result.Provider);
        Assert.Equal(2, result.Foods.Count);
        var food = result.Foods[0];
        Assert.Equal("Arroz con pollo", food.Name);
        Assert.Equal("Chicken and rice", food.NameEn);
        Assert.Equal("chicken rice cooked", food.NutritionQuery);
        Assert.Equal(new CoppAddresd.Application.DTOs.FoodAi.EstimatedNutrientsDto(150m, 10m, 20m, 3m, 1m),
            food.EstimatedNutrients);
        Assert.Equal(0.94, food.Confidence);
        Assert.Equal((120, 80, 300, 180),
            (food.BoundingBox.X, food.BoundingBox.Y, food.BoundingBox.Width, food.BoundingBox.Height));
        Assert.Equal("aGVsbG8=", food.Segmentation!.Mask);
        Assert.Equal(52341, food.Segmentation.AreaPixels);
        Assert.Equal("medium", food.Portion!.PortionSize);
        Assert.Equal(118, food.Portion.EstimatedGrams);
        Assert.Equal(0.55, food.Portion.Confidence);
        Assert.Equal("basic_reference", food.Portion.Method);
        Assert.Null(result.Foods[1].Portion);
        Assert.Null(result.Foods[1].Segmentation);
        Assert.Null(result.Foods[1].NameEn);
    }

    [Fact]
    public async Task SendImageAsync_BlocksImageBeforeAnyProviderOrFallback()
    {
        using var transport = new RejectingTransport();
        using var http = new HttpClient(transport);
        var client = CreateClient(http, blockRemoteVision: true);
        using var image = new MemoryStream("synthetic pixels and lucia.perez@example.invalid metadata"u8.ToArray());

        var error = await Assert.ThrowsAsync<FoodAiException>(() => client.SendImageAsync(
            Guid.NewGuid(), image, "Lucia Perez - ACC-42759.png", "image/png"));

        Assert.Equal(503, error.StatusCode);
        Assert.Equal(FoodAiException.ImagePrivacyUnavailable, error.Detail);
        Assert.Equal(0, transport.Attempts);
        Assert.Equal(0, image.Position);
    }

    [Fact]
    public async Task SendImageAsync_PropagatesCancellationBeforeThePrivacyCheck()
    {
        using var transport = new RejectingTransport();
        using var http = new HttpClient(transport);
        using var source = new CancellationTokenSource();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateClient(http, true).SendImageAsync(
            Guid.NewGuid(), Stream.Null, "exam.png", "image/png", source.Token));
        Assert.Equal(0, transport.Attempts);
    }

    [Fact]
    public async Task SendImageAsync_DoesNotExposeUpstreamErrorBody()
    {
        const string identifyingText = "lucia.perez@example.invalid";
        using var transport = new StubTransport((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(identifyingText),
            }));
        using var http = new HttpClient(transport);
        var exception = await Assert.ThrowsAsync<FoodAiException>(() => CreateClient(http)
            .SendImageAsync(Guid.NewGuid(), Stream.Null, "photo.jpg", "image/jpeg"));

        Assert.Equal(400, exception.StatusCode);
        Assert.DoesNotContain(identifyingText, exception.Detail);
    }

    private static FoodAiClient CreateClient(HttpClient http, bool? blockRemoteVision = null) => new(
        http,
        Options.Create(new FoodAiSettings { BaseUrl = "https://foodai.test" }),
        NullLogger<FoodAiClient>.Instance,
        blockRemoteVision is { } configured
            ? Options.Create(new ProviderPrivacySettings { BlockRemoteVision = configured })
            : null);

    private sealed class StubTransport(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            handle(request, cancellationToken);
    }

    private sealed class RejectingTransport : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            throw new InvalidOperationException("La imagen no debe llegar a la frontera HTTP.");
        }
    }
}
