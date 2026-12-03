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
