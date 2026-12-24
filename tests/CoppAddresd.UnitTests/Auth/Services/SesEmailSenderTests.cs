using System.Net;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace CoppAddresd.UnitTests.Auth.Services;

public sealed class SesEmailSenderTests
{
    private const string Sender = "info@antaresbiohacking.com";
    private const string To = "reset-test@example.test";
    private const string Link = "https://www.agenticwellness.ai/recuperar-cuenta#token=unit-test-secret";
    private readonly IAmazonSimpleEmailServiceV2 _client = Substitute.For<IAmazonSimpleEmailServiceV2>();
    private readonly CapturingLogger _logger = new();

    private SesEmailSender CreateSender() => new(() => _client, new(Sender, "us-east-2"), _logger);
    private SesEmailSender CreateActivationSender() => new(() => _client,
        SesEmailSender.ReadActivationConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
        [
            new("Email:ActivationTransport", "Ses"),
            new("Email:PasswordResetSesRegion", "us-east-2"),
            new("Email:From", Sender),
        ]).Build())!, _logger);
    private SesEmailSender CreateGeneralSender() => new(() => _client,
        SesEmailSender.ReadGeneralConfiguration(new ConfigurationBuilder().AddInMemoryCollection(
        [
            new("Email:Transport", "Ses"),
            new("Email:PasswordResetSesRegion", "us-east-2"),
            new("Email:From", Sender),
        ]).Build())!, _logger);
    private static EmailMessage ResetEmail => new(To, "Nueva contraseña", $"<a href=\"{Link}\">Restablecer</a>", Link)
    {
        TemplateCode = "PWD-01",
    };

    [Fact]
    public async Task Send_UsesOneRecipientAndInlineAttachmentWithoutLoggingSensitiveData()
    {
        var bytes = new byte[] { 12, 34, 56 };
        MemoryStream? attachmentContent = null;
        _client.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var request = call.Arg<SendEmailRequest>();
                Assert.Equal(Sender, request.FromEmailAddress);
                Assert.Equal(To, Assert.Single(request.Destination.ToAddresses));
                Assert.True(request.Destination.CcAddresses is null or { Count: 0 });
                Assert.True(request.Destination.BccAddresses is null or { Count: 0 });
                var simple = request.Content.Simple;
                Assert.Equal("UTF-8", simple.Subject.Charset);
                Assert.Equal(ResetEmail.Subject, simple.Subject.Data);
                Assert.Equal(ResetEmail.HtmlBody, simple.Body.Html.Data);
                Assert.Equal(ResetEmail.PlainTextBody, simple.Body.Text.Data);
                var attachment = Assert.Single(simple.Attachments);
                Assert.Equal("reset-logo", attachment.ContentId);
                Assert.Equal("image/png", attachment.ContentType);
                Assert.Equal("image-1.png", attachment.FileName);
                Assert.Equal(AttachmentContentDisposition.INLINE, attachment.ContentDisposition);
                attachmentContent = attachment.RawContent;
                Assert.Equal(bytes, attachmentContent.ToArray());
                return Task.FromResult(new SendEmailResponse { HttpStatusCode = HttpStatusCode.OK, MessageId = "opaque-aws-id" });
            });

        using var cancel = new CancellationTokenSource();
        await CreateSender().SendAsync(ResetEmail with { InlineImages = [new("reset-logo", bytes, "image/png")] }, cancel.Token);
        await _client.Received(1).SendEmailAsync(Arg.Any<SendEmailRequest>(), cancel.Token);
        Assert.NotNull(attachmentContent);
        Assert.False(attachmentContent.CanRead);
        Assert.Equal("Correo PWD-01: aceptado por Amazon SES", Assert.Single(_logger.Entries));
    }

    [Theory]
    [InlineData("ACT-01", To)]
    [InlineData("PWD-01", "first@example.test,other@example.test")]
    [InlineData("PWD-01", "Another <reset-test@example.test>")]
    public async Task Send_DoesNotSendOtherTemplatesOrMultipleRecipients(string template, string recipient)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateSender().SendAsync(ResetEmail with { TemplateCode = template, To = recipient }));
        Assert.Empty(_client.ReceivedCalls());
    }

    [Theory]
    [InlineData("PAID-ACTIVATION-APP-DEMO")]
    [InlineData("PAID-ACTIVATION-DEMO")]
    public async Task ActivationSender_SendsOnlyActivationTemplates(string template)
    {
        _client.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SendEmailResponse { HttpStatusCode = HttpStatusCode.OK, MessageId = "opaque-aws-id" }));
        var sender = CreateActivationSender();

        await sender.SendAsync(ResetEmail with { TemplateCode = template });
        await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendAsync(ResetEmail));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendAsync(ResetEmail with { TemplateCode = "ACT-01" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sender.SendAsync(ResetEmail with { TemplateCode = null }));

        await _client.Received(1).SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>());
        Assert.Equal($"Correo {template}: aceptado por Amazon SES", Assert.Single(_logger.Entries));
    }

    [Theory]
    [InlineData("ACT-01")]
    [InlineData("BIEN-01")]
    [InlineData("PWD-01")]
    [InlineData(null)]
    public async Task GeneralSender_SendsAnyTemplateButStillOnlyOneRecipient(string? template)
    {
        _client.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SendEmailResponse { HttpStatusCode = HttpStatusCode.OK, MessageId = "opaque-aws-id" }));
        var sender = CreateGeneralSender();

        await sender.SendAsync(ResetEmail with { TemplateCode = template });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sender.SendAsync(ResetEmail with { TemplateCode = template, To = "first@example.test,other@example.test" }));

        await _client.Received(1).SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>());
        var log = Assert.Single(_logger.Entries);
        Assert.Equal($"Correo {template ?? "SIN-PLANTILLA"}: aceptado por Amazon SES", log);
        Assert.DoesNotContain(To, log);
    }

    [Fact]
    public async Task ResetSender_DoesNotSendActivationTemplates()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateSender().SendAsync(ResetEmail with { TemplateCode = "PAID-ACTIVATION-APP-DEMO" }));
        Assert.Empty(_client.ReceivedCalls());
    }

    [Fact]
    public async Task Send_DoesNotExposeProviderExceptionOrRecipient()
    {
        _client.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<SendEmailResponse>(
                new AmazonSimpleEmailServiceV2Exception($"SES error for {To} and {Link}") { StatusCode = HttpStatusCode.Forbidden }));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateSender().SendAsync(ResetEmail));

        Assert.Null(exception.InnerException);
        Assert.DoesNotContain(To, exception.ToString());
        Assert.DoesNotContain(Link, exception.ToString());
        var log = Assert.Single(_logger.Entries);
        Assert.Contains("HTTP 403", log);
        Assert.DoesNotContain(To, log);
        Assert.DoesNotContain(Link, log);
        Assert.All(_logger.Exceptions, Assert.Null);
    }

    [Fact]
    public async Task Send_RequiresAnAcceptanceIdBeforeLoggingSuccess()
    {
        _client.SendEmailAsync(Arg.Any<SendEmailRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SendEmailResponse { HttpStatusCode = HttpStatusCode.OK }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateSender().SendAsync(ResetEmail));
        Assert.Empty(_logger.Entries);
    }

    private sealed class CapturingLogger : ILogger<SesEmailSender>
    {
        internal List<string> Entries { get; } = [];
        internal List<Exception?> Exceptions { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(formatter(state, exception));
            Exceptions.Add(exception);
        }
    }
}
