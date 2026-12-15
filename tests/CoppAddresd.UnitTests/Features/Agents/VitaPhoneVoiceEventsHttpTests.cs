using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using CoppAddresd.Api;
using CoppAddresd.Application.Features.Agents.Vita;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;

namespace CoppAddresd.UnitTests.Features.Agents;

/// <summary>Ruta del teléfono con el pipeline HTTP y JWT reales; la cola hacia AI es un doble.</summary>
public sealed class VitaPhoneVoiceEventsHttpTests
{
    private const string Route = "/api/v1/vita/me/voice/events";
    private const string SigningKey = "synthetic-phone-events-jwt-signing-material-only";
    private const string Phrase = "me duele la cabeza";
    private static readonly Guid Owner = Guid.NewGuid();

    private sealed class Recorder : IVitaVoiceEvents
    {
        public ConcurrentQueue<VitaVoiceEventBatch> Batches { get; } = new();
        public void Emit(VitaVoiceEventBatch batch) => Batches.Enqueue(batch);
    }

    private static WebApplicationFactory<ApiEntryPoint> Host(Recorder? events) =>
        new WebApplicationFactory<ApiEntryPoint>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("SkipDatabaseInitialization", "true");
            builder.UseSetting("Storage:SignatureKey", "synthetic-signature-only-for-phone-events");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=1;Database=unused;Username=unused");
            builder.UseSetting("Jwt:Secret", SigningKey);
            builder.UseSetting("Jwt:Issuer", "phone-events-tests");
            builder.UseSetting("Jwt:ValidAudiences:0", "app");
            builder.UseSetting("Jwt:ValidAudiences:1", "erp");
            builder.UseSetting("AuthService:BaseUrl", "http://auth.test");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                if (events is not null) services.AddSingleton<IVitaVoiceEvents>(events);
                services.AddHttpClient("ErpSessionValidation").ConfigurePrimaryHttpMessageHandler(() => new Valid());
            });
        });

    private sealed class Valid : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, object body, string? audience = "app",
        Guid? user = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = JsonContent.Create(body) };
        if (audience is not null)
        {
            var token = new JwtSecurityToken("phone-events-tests", audience,
                [new Claim(JwtRegisteredClaimNames.Sub, (user ?? Owner).ToString())],
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(
                    new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256));
            request.Headers.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        }
        return await client.SendAsync(request);
    }

    private static Dictionary<string, object?> Event(params (string Key, object? Value)[] changes)
    {
        var item = new Dictionary<string, object?> { ["id"] = Guid.NewGuid(), ["stage"] = "card_shown", ["code"] = "shown", ["seq"] = 0 };
        foreach (var (key, value) in changes) item[key] = value;
        return item;
    }

    private static Dictionary<string, object?> Body(params (string Key, object? Value)[] changes)
    {
        var body = new Dictionary<string, object?> { ["sessionId"] = "session-1", ["events"] = new[] { Event() } };
        foreach (var (key, value) in changes) body[key] = value;
        return body;
    }

    [Fact]
    public async Task OwnerComesFromTheTokenAndTheAnswerNeverTellsWhoseSessionItIs()
    {
        var events = new Recorder();
        await using var host = Host(events); using var client = host.CreateClient();
        var id = Guid.NewGuid();
        using var own = await PostAsync(client, Body(("release", "1.8.0"), ("events", new[]
            { Event(("id", id), ("elapsedMs", 812), ("screen", "wellness-diet"), ("tool", "record_meal")) })));
        var other = Guid.NewGuid();
        using var foreign = await PostAsync(client, Body(), user: other);

        Assert.Equal((HttpStatusCode.Accepted, HttpStatusCode.Accepted), (own.StatusCode, foreign.StatusCode));
        Assert.Equal(await own.Content.ReadAsStringAsync(), await foreign.Content.ReadAsStringAsync());
        Assert.Equal([Owner, other], events.Batches.Select(batch => batch.UserId!.Value));
        var sent = events.Batches.First();
        Assert.Equal(("app", "session-1", "1.8.0", null, null),
            (sent.Source, sent.SessionId, sent.Release, sent.SessionToken, sent.ProviderTurn));
        Assert.Equal(new VitaVoiceEvent(id, "card_shown", "shown", ElapsedMs: 812, Screen: "wellness-diet", Tool: "record_meal"),
            Assert.Single(sent.Events));
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("erp", HttpStatusCode.Forbidden)]
    public async Task OnlyTheAppCanPost(string? audience, HttpStatusCode expected)
    {
        var events = new Recorder();
        await using var host = Host(events); using var client = host.CreateClient();
        using var response = await PostAsync(client, Body(), audience);
        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(events.Batches);
    }

    public static TheoryData<string> Invalid => new(new[]
    {
        Body(("sessionId", Phrase)), Body(("sessionId", null)), Body(("release", Phrase)), Body(("userId", Guid.NewGuid())),
        Body(("events", Array.Empty<object>())), Body(("events", Enumerable.Range(0, 51).Select(_ => Event()).ToArray())),
        Body(("events", new[] { Event(("stage", Phrase)) })), Body(("events", new[] { Event(("code", Phrase)) })),
        Body(("events", new[] { Event(("screen", Phrase)) })), Body(("events", new[] { Event(("tool", Phrase)) })),
        Body(("events", new[] { Event(("elapsedMs", -1)) })), Body(("events", new[] { Event(("text", Phrase)) })),
        Body(("events", new[] { Event(("amount", 3)) })), Body(("events", new object?[] { null })),
    }.Select(body => JsonSerializer.Serialize(body)));

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task FreeTextAndUnknownFieldsAreRejectedWithoutRepeatingThem(string body)
    {
        var events = new Recorder();
        await using var host = Host(events); using var client = host.CreateClient();
        using var response = await PostAsync(client, JsonDocument.Parse(body).RootElement);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(Phrase, await response.Content.ReadAsStringAsync());
        Assert.Empty(events.Batches);
    }

    [Fact]
    public async Task SwitchOffAnswersNotFound()
    {
        await using var host = Host(null); using var client = host.CreateClient();
        using var response = await PostAsync(client, Body());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task LimitIsPerPatient()
    {
        await using var host = Host(new Recorder()); using var client = host.CreateClient();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 130; i++)
        {
            using var response = await PostAsync(client, Body());
            codes.Add(response.StatusCode);
        }
        // Margen por si la ventana de un minuto cambia a mitad.
        Assert.Contains(HttpStatusCode.TooManyRequests, codes);
        Assert.All(codes.Take(60), code => Assert.Equal(HttpStatusCode.Accepted, code));
        using var other = await PostAsync(client, Body(), user: Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Accepted, other.StatusCode);
    }
}
