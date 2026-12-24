using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using CoppAddresd.Auth.Interfaces;
using MailAddress = System.Net.Mail.MailAddress;

namespace CoppAddresd.Auth.Services;

internal sealed class SesEmailSender(
    Func<IAmazonSimpleEmailServiceV2> getClient,
    SesEmailSender.Settings settings,
    ILogger<SesEmailSender> logger
) : IEmailSender
{
    private const string ResetTemplate = "PWD-01";
    private const string ApprovedSender = "info@antaresbiohacking.com";
    private const string ApprovedRegion = "us-east-2";

    internal sealed record Settings(
        string From, string Region, IReadOnlySet<string>? Templates = null, bool AnyTemplate = false)
    {
        internal IReadOnlySet<string> AllowedTemplates => Templates ?? ResetTemplates;
    }

    private static readonly IReadOnlySet<string> ResetTemplates = new HashSet<string>(StringComparer.Ordinal) { ResetTemplate };

    // Solo los correos de activación de membresía; el correo de verificación del checkout y las
    // invitaciones del ERP no pasan por SES.
    private static readonly IReadOnlySet<string> ActivationTemplates = new HashSet<string>(StringComparer.Ordinal)
    {
        TransactionalEmailTemplate.PaidActivationDemoCode,
        TransactionalEmailTemplate.PaidActivationAppDemoCode,
    };

    internal static Settings? ReadConfiguration(IConfiguration configuration) =>
        Read(configuration, "Email:PasswordResetTransport", ResetTemplates);

    internal static Settings? ReadActivationConfiguration(IConfiguration configuration) =>
        Read(configuration, "Email:ActivationTransport", ActivationTemplates);

    /// <summary>Todos los correos de Auth (cualquier plantilla o mensaje sin plantilla) por SES.</summary>
    internal static Settings? ReadGeneralConfiguration(IConfiguration configuration) =>
        Read(configuration, "Email:Transport", ResetTemplates, anyTemplate: true);

    private static Settings? Read(
        IConfiguration configuration, string transportKey, IReadOnlySet<string> templates, bool anyTemplate = false)
    {
        var transport = configuration[transportKey];
        if (string.IsNullOrEmpty(transport) || string.Equals(transport, "Smtp", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!string.Equals(transport, "Ses", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{transportKey} debe ser Smtp o Ses.");
        if (!string.Equals(configuration["Email:PasswordResetSesRegion"], ApprovedRegion, StringComparison.Ordinal))
            throw new InvalidOperationException("Email:PasswordResetSesRegion debe coincidir con la región SES verificada.");
        var sender = configuration["Email:From"];
        if (sender is null || !string.Equals(sender, ApprovedSender, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Email:From debe coincidir con el remitente SES autorizado.");

        return new(sender, ApprovedRegion, templates, anyTemplate);
    }

    internal static void AddServices(IServiceCollection services, Settings settings)
    {
        AddClient(services, settings.Region);
        // Confirmation/HSTS/readiness must not depend on resolving SMTP or SES credentials.
        // Create the SES client only when the recovery worker needs to submit a message.
        services.AddSingleton(settings);
        services.AddScoped(sp => Create(sp, settings));
    }

    internal static void AddGeneralServices(IServiceCollection services, Settings settings)
    {
        AddClient(services, settings.Region);
        services.AddScoped<IEmailSender>(sp => Create(sp, settings));
    }

    internal static void AddActivationServices(IServiceCollection services, Settings settings)
    {
        AddClient(services, settings.Region);
        services.AddScoped(sp => new PaidActivationEmailSender(Create(sp, settings)));
    }

    private static void AddClient(IServiceCollection services, string region)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(IAmazonSimpleEmailServiceV2)))
            return;
        // Do not fall back to developer profiles or environment access keys.
        services.AddSingleton(_ => new GenericContainerCredentials());
        services.AddSingleton<IAmazonSimpleEmailServiceV2>(sp => new AmazonSimpleEmailServiceV2Client(
            sp.GetRequiredService<GenericContainerCredentials>(), new AmazonSimpleEmailServiceV2Config
            {
                RegionEndpoint = RegionEndpoint.GetBySystemName(region),
                MaxErrorRetry = 0, // An ambiguous network failure may follow an accepted submission.
                Timeout = TimeSpan.FromSeconds(12),
                DisableLogging = true, // SDK diagnostics must never print addresses or links.
                IgnoreConfiguredEndpointUrls = true,
            }));
    }

    private static SesEmailSender Create(IServiceProvider sp, Settings settings) => new(
        () => sp.GetRequiredService<IAmazonSimpleEmailServiceV2>(),
        settings,
        sp.GetRequiredService<ILogger<SesEmailSender>>());

    public async Task SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        var template = message.TemplateCode;
        if (!settings.AnyTemplate && (template is null || !settings.AllowedTemplates.Contains(template)))
            throw new InvalidOperationException("El transporte SES no admite esta plantilla de correo.");
        template ??= "SIN-PLANTILLA";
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
                    _ => throw new InvalidOperationException("Tipo de imagen no admitido en la plantilla de correo."),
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
                throw new InvalidOperationException("SES no confirmó la aceptación del correo.");

            logger.LogInformation("Correo {TemplateCode}: aceptado por Amazon SES", template);
        }
        catch (AmazonServiceException exception)
        {
            // AWS responses may contain the sender, recipient or submitted payload. Do not pass
            // the exception to the logger or attach it as an inner exception.
            logger.LogWarning("Correo {TemplateCode}: fallo SES (HTTP {StatusCode}; {ErrorType})",
                template, (int)exception.StatusCode, exception.GetType().Name);
            throw new InvalidOperationException("SES no aceptó el correo.");
        }
        finally
        {
            foreach (var attachment in attachments)
                attachment.RawContent.Dispose();
        }
    }

    private static Content Utf8(string value) => new() { Charset = "UTF-8", Data = value };
}

/// <summary>Remitente de los correos de activación de membresía; usa SES solo si el transporte está habilitado.</summary>
internal sealed record PaidActivationEmailSender(IEmailSender Sender);
