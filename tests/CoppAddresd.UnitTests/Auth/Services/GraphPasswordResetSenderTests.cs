using System.Net;
using System.Text;
using System.Text.Json;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CoppAddresd.UnitTests.Auth.Services;

public sealed class GraphPasswordResetSenderTests
{
    private const string TenantId = "11111111-2222-3333-4444-555555555555";
    private const string ClientId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string SenderObjectId = "12345678-1234-1234-1234-123456789012";
    private const string ClientSecret = "demo+&secret";
    private const string AccessToken = "demo-access-token";
    private const string Address = "recipient@demo.example.test";
    private const string Subject = "Reset your password";
    private const string Html = "<p>Reset link</p><img src=\"cid:logo\">";

    [Fact]
    public async Task SendAsync_UsesScopedGraphMailboxAndDoesNotSaveRecoveryMessage()
    {
        using var transport = new RecordingHandler(HttpStatusCode.OK, HttpStatusCode.Accepted);
        var sender = CreateSender(transport);

        await sender.SendAsync(Message);

        Assert.Collection(transport.Requests,
            token =>
            {
                Assert.Equal(HttpMethod.Post, token.Method);
                Assert.Equal($"https://login.microsoftonline.com/{TenantId}/oauth2/v2.0/token", token.Uri);
                Assert.Null(token.Authorization);
                Assert.Equal("application/x-www-form-urlencoded", token.ContentType);
                var form = ParseForm(token.Body);
                Assert.Equal("client_credentials", form["grant_type"]);
                Assert.Equal(ClientId, form["client_id"]);
                Assert.Equal(ClientSecret, form["client_secret"]);
                Assert.Equal("https://graph.microsoft.com/.default", form["scope"]);
            },
            send =>
            {
                Assert.Equal(HttpMethod.Post, send.Method);
                Assert.Equal($"https://graph.microsoft.com/v1.0/users/{SenderObjectId}/sendMail", send.Uri);
                Assert.Equal($"Bearer {AccessToken}", send.Authorization);
                Assert.Equal("application/json", send.ContentType);
                Assert.DoesNotContain(ClientSecret, send.Body);

                using var json = JsonDocument.Parse(send.Body);
                Assert.False(json.RootElement.GetProperty("saveToSentItems").GetBoolean());
                var message = json.RootElement.GetProperty("message");
                Assert.Equal(Subject, message.GetProperty("subject").GetString());
                var body = message.GetProperty("body");
                Assert.Equal("html", body.GetProperty("contentType").GetString(), ignoreCase: true);
                Assert.Equal(Html, body.GetProperty("content").GetString());
                var recipient = Assert.Single(message.GetProperty("toRecipients").EnumerateArray());
                Assert.Equal(Address, recipient.GetProperty("emailAddress").GetProperty("address").GetString());
                var attachment = Assert.Single(message.GetProperty("attachments").EnumerateArray());
                Assert.Equal("#microsoft.graph.fileAttachment", attachment.GetProperty("@odata.type").GetString());
                Assert.Equal("logo", attachment.GetProperty("contentId").GetString());
                Assert.Equal("image/png", attachment.GetProperty("contentType").GetString());
                Assert.Equal("AQID", attachment.GetProperty("contentBytes").GetString());
                Assert.True(attachment.GetProperty("isInline").GetBoolean());
            });
    }

    [Fact]
    public async Task SendAsync_TokenRejectionDoesNotAttemptGraphDelivery()
    {
        using var transport = new RecordingHandler(HttpStatusCode.Unauthorized, HttpStatusCode.Accepted);
        var sender = CreateSender(transport);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => sender.SendAsync(Message));

        var token = Assert.Single(transport.Requests);
        Assert.Equal($"https://login.microsoftonline.com/{TenantId}/oauth2/v2.0/token", token.Uri);
        AssertSanitized(error);
    }

    [Fact]
    public async Task SendAsync_GraphRejectionIsSurfacedWithoutProviderResponseOrSecrets()
    {
        using var transport = new RecordingHandler(HttpStatusCode.OK, HttpStatusCode.Forbidden);
        var sender = CreateSender(transport);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => sender.SendAsync(Message));

        Assert.Equal(2, transport.Requests.Count);
        Assert.Equal($"https://graph.microsoft.com/v1.0/users/{SenderObjectId}/sendMail", transport.Requests[1].Uri);
        AssertSanitized(error);
    }

    private static EmailMessage Message => new(Address, Subject, Html, "Reset link", [new("logo", [1, 2, 3], "image/png")])
    {
        TemplateCode = "PWD-01",
    };

    private static GraphPasswordResetSender CreateSender(RecordingHandler transport) => new(
        new TestClientFactory(transport),
        Options.Create(new EmailSettings
        {
            From = "sender@demo.example.test",
            PasswordResetGraph = new PasswordResetGraphSettings
            {
                TenantId = TenantId,
                ClientId = ClientId,
                ClientSecret = ClientSecret,
                SenderObjectId = SenderObjectId,
            },
        }),
        NullLogger<GraphPasswordResetSender>.Instance);

    private static void AssertSanitized(Exception error)
    {
        var detail = error.ToString();
        Assert.DoesNotContain(RecordingHandler.ProviderDetail, detail);
        Assert.DoesNotContain(Address, detail);
        Assert.DoesNotContain(ClientSecret, detail);
        Assert.DoesNotContain(AccessToken, detail);
    }

    private static Dictionary<string, string> ParseForm(string body) => body.Split('&')
        .Select(field => field.Split('=', 2))
        .ToDictionary(field => WebUtility.UrlDecode(field[0]), field => WebUtility.UrlDecode(field[1]));

    private sealed class TestClientFactory(RecordingHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingHandler(HttpStatusCode tokenStatus, HttpStatusCode sendStatus) : HttpMessageHandler
    {
        internal const string ProviderDetail = "provider-private-details";
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentType?.MediaType,
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));

            var tokenRequest = Requests.Count == 1;
            var status = tokenRequest ? tokenStatus : sendStatus;
            var response = new HttpResponseMessage(status);
            if (tokenRequest && status == HttpStatusCode.OK)
            {
                response.Content = new StringContent(JsonSerializer.Serialize(new
                {
                    access_token = AccessToken,
                    token_type = "Bearer",
                    expires_in = 3600,
                }), Encoding.UTF8, "application/json");
            }
            else if (status != HttpStatusCode.Accepted)
            {
                response.Content = new StringContent(JsonSerializer.Serialize(new
                {
                    error = new { message = $"{ProviderDetail} {Address} {ClientSecret} {AccessToken}" },
                }), Encoding.UTF8, "application/json");
            }
            return response;
        }
    }

    private sealed record CapturedRequest(HttpMethod Method, string Uri, string? Authorization, string? ContentType, string Body);
}
