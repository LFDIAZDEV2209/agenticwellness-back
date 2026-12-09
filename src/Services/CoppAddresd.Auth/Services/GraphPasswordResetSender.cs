using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Interfaces;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Auth.Services;

/// <summary>Envío PWD-01 con un principal de Exchange limitado al buzón remitente.</summary>
public sealed class GraphPasswordResetSender(
    IHttpClientFactory clientFactory,
    IOptions<EmailSettings> settings,
    ILogger<GraphPasswordResetSender> logger) : IEmailSender
{
    public const string ClientName = "PasswordResetGraph";
    public const string ProviderName = "MicrosoftGraph";

    public async Task SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        if (message.TemplateCode != "PWD-01")
            throw new InvalidOperationException("Microsoft Graph is restricted to password reset messages.");

        var email = settings.Value;
        var graph = email.PasswordResetGraph;
        if (!graph.IsConfigured())
            throw new InvalidOperationException("Incomplete Microsoft Graph password reset configuration.");

        var tenant = Guid.Parse(graph.TenantId!);
        var clientId = Guid.Parse(graph.ClientId!);
        var sender = Guid.Parse(graph.SenderObjectId!);
        using var client = clientFactory.CreateClient(ClientName);
        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post,
            $"https://login.microsoftonline.com/{tenant:D}/oauth2/v2.0/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId.ToString("D"),
                ["client_secret"] = graph.ClientSecret!,
                ["scope"] = "https://graph.microsoft.com/.default",
            }),
        };
        using var tokenResponse = await client.SendAsync(tokenRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!tokenResponse.IsSuccessStatusCode)
            throw ProviderFailure("token", tokenResponse.StatusCode);

        var access = await tokenResponse.Content.ReadFromJsonAsync<GraphTokenResponse>(cancellationToken: ct);
        if (string.IsNullOrWhiteSpace(access?.AccessToken))
            throw new InvalidOperationException("Microsoft Graph password reset token response was incomplete.");

        var html = !string.IsNullOrWhiteSpace(message.HtmlBody);
        using var sendRequest = new HttpRequestMessage(HttpMethod.Post,
            $"https://graph.microsoft.com/v1.0/users/{sender:D}/sendMail")
        {
            Content = JsonContent.Create(new
            {
                message = new
                {
                    subject = message.Subject,
                    body = new { contentType = html ? "HTML" : "Text", content = html ? message.HtmlBody : message.PlainTextBody ?? "" },
                    toRecipients = new[] { new { emailAddress = new { address = message.To } } },
                    from = new { emailAddress = new { address = email.From, name = EmailSettings.ResolveBrandName(email.FromName) } },
                    attachments = (message.InlineImages ?? []).Select(image => new GraphInlineAttachment(image)),
                },
                saveToSentItems = false,
            }),
        };
        sendRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access.AccessToken);
        using var sent = await client.SendAsync(sendRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        if (sent.StatusCode != HttpStatusCode.Accepted)
            throw ProviderFailure("sendMail", sent.StatusCode);

        logger.LogInformation("Correo PWD-01: aceptado por Microsoft Graph");
    }

    private HttpRequestException ProviderFailure(string stage, HttpStatusCode status)
    {
        logger.LogWarning("Correo PWD-01: fallo Microsoft Graph en {Stage} (HTTP {StatusCode})", stage, (int)status);
        return new HttpRequestException($"Microsoft Graph password reset {stage} failed (HTTP {(int)status}).", null, status);
    }

    private sealed record GraphTokenResponse([property: JsonPropertyName("access_token")] string? AccessToken);

    private sealed class GraphInlineAttachment(EmailInlineImage image)
    {
        [JsonPropertyName("@odata.type")]
        public string ODataType => "#microsoft.graph.fileAttachment";
        public string Name => image.ContentId;
        public string ContentType => image.ContentType;
        public string ContentId => image.ContentId;
        public bool IsInline => true;
        public byte[] ContentBytes => image.Content;
    }
}
