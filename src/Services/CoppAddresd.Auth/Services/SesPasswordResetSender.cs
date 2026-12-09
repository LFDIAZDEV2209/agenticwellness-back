using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using CoppAddresd.Auth.Interfaces;
using MailAddress = System.Net.Mail.MailAddress;

namespace CoppAddresd.Auth.Services;

internal sealed class SesPasswordResetSender(
    Func<IAmazonSimpleEmailServiceV2> getClient,
    SesPasswordResetSender.Settings settings,
    ILogger<SesPasswordResetSender> logger
) : IEmailSender
{
    private const string ResetTemplate = "PWD-01";
    private const string ApprovedSender = "info@coppadresd.com";
    private const string ApprovedRegion = "us-east-2";

    internal sealed record Settings(string From, string Region);

    internal static Settings? ReadConfiguration(IConfiguration configuration)
    {
        var transport = configuration["Email:PasswordResetTransport"];
        if (string.IsNullOrEmpty(transport) || string.Equals(transport, "Smtp", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!string.Equals(transport, "Ses", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Email:PasswordResetTransport debe ser Smtp o Ses.");
        if (!string.Equals(configuration["Email:PasswordResetSesRegion"], ApprovedRegion, StringComparison.Ordinal))
            throw new InvalidOperationException("Email:PasswordResetSesRegion debe coincidir con la región SES verificada.");
        var sender = configuration["Email:From"];
        if (sender is null || !string.Equals(sender, ApprovedSender, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Email:From debe coincidir con el remitente SES autorizado para recuperación.");

        return new(sender, ApprovedRegion);
    }

    internal static void AddServices(IServiceCollection services, Settings settings)
    {
        services.AddSingleton(settings);
        // Do not fall back to developer profiles or environment access keys.
        services.AddSingleton(_ => new GenericContainerCredentials());
        services.AddSingleton<IAmazonSimpleEmailServiceV2>(sp => new AmazonSimpleEmailServiceV2Client(
            sp.GetRequiredService<GenericContainerCredentials>(), new AmazonSimpleEmailServiceV2Config
            {
                RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region),
                MaxErrorRetry = 0, // An ambiguous network failure may follow an accepted submission.
                Timeout = TimeSpan.FromSeconds(12),
                DisableLogging = true, // SDK diagnostics must never print addresses or reset links.
                IgnoreConfiguredEndpointUrls = true,
            }));
        // Confirmation/HSTS/readiness must not depend on resolving SMTP or SES credentials.
        // Create the SES client only when the recovery worker needs to submit a message.
        services.AddScoped(sp => new SesPasswordResetSender(
            () => sp.GetRequiredService<IAmazonSimpleEmailServiceV2>(),
            settings,
            sp.GetRequiredService<ILogger<SesPasswordResetSender>>()));
    }

    public async Task SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        if (!string.Equals(message.TemplateCode, ResetTemplate, StringComparison.Ordinal))
            throw new InvalidOperationException("El transporte SES solo admite correo de recuperación.");
        if (!MailAddress.TryCreate(message.To, out var recipient)
            || !string.Equals(recipient.Address, message.To, StringComparison.Ordinal))
            throw new InvalidOperationException("El transporte SES requiere una sola dirección de correo.");

        ct.ThrowIfCancellationRequested();
        var attachments = new List<Attachment>();
        try
        {
            foreach (var image in message.InlineImages ?? [])
            {
                var extension = image.ContentType switch
                {
                    "image/png" => "png",
                    "image/jpeg" => "jpg",
                    "image/gif" => "gif",
                    "image/webp" => "webp",
                    _ => throw new InvalidOperationException("Tipo de imagen no admitido en la plantilla de recuperación."),
                };
                attachments.Add(new Attachment
                {
                    ContentDisposition = AttachmentContentDisposition.INLINE,
                    ContentTransferEncoding = AttachmentContentTransferEncoding.BASE64,
                    ContentId = image.ContentId,
                    ContentType = image.ContentType,
                    FileName = $"image-{attachments.Count + 1}.{extension}",
                    RawContent = new MemoryStream(image.Content, writable: false),
                });
            }

            var response = await getClient().SendEmailAsync(new SendEmailRequest
            {
                FromEmailAddress = settings.From,
                Destination = new Destination { ToAddresses = [recipient.Address] },
                Content = new EmailContent
                {
                    Simple = new Message
                    {
                        Subject = Utf8(message.Subject),
                        Body = new Body
                        {
                            Html = Utf8(message.HtmlBody),
                            Text = string.IsNullOrWhiteSpace(message.PlainTextBody) ? null : Utf8(message.PlainTextBody),
                        },
                        Attachments = attachments.Count == 0 ? null : attachments,
                    },
                },
            }, ct);
            if (response.HttpStatusCode != HttpStatusCode.OK || string.IsNullOrWhiteSpace(response.MessageId))
                throw new InvalidOperationException("SES no confirmó la aceptación del correo de recuperación.");

            logger.LogInformation("Correo PWD-01: aceptado por Amazon SES");
        }
        catch (AmazonServiceException exception)
        {
            // AWS responses may contain the sender, recipient or submitted payload. Do not pass
            // the exception to the logger or attach it as an inner exception.
            logger.LogWarning("Correo PWD-01: fallo SES (HTTP {StatusCode}; {ErrorType})",
                (int)exception.StatusCode, exception.GetType().Name);
            throw new InvalidOperationException("SES no aceptó el correo de recuperación.");
        }
        finally
        {
            foreach (var attachment in attachments)
                attachment.RawContent.Dispose();
        }
    }

    private static Content Utf8(string value) => new() { Charset = "UTF-8", Data = value };
}
