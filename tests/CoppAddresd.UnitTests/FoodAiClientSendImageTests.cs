using CoppAddresd.Application.Common;
using CoppAddresd.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CoppAddresd.UnitTests;

public sealed class FoodAiClientSendImageTests
{
    [Fact]
    public async Task SendImageAsync_BlocksImageBeforeAnyProviderOrFallback()
    {
        using var transport = new RejectingTransport();
        using var http = new HttpClient(transport);
        var client = CreateClient(http);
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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateClient(http).SendImageAsync(
            Guid.NewGuid(), Stream.Null, "exam.png", "image/png", source.Token));
        Assert.Equal(0, transport.Attempts);
    }

    private static FoodAiClient CreateClient(HttpClient http) => new(
        http,
        Options.Create(new FoodAiSettings { BaseUrl = "https://foodai.test" }),
        NullLogger<FoodAiClient>.Instance);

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
