using CoppAddresd.Api.Middleware;
using CoppAddresd.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace CoppAddresd.UnitTests.Chat;

public sealed class AiRequestLoggingTests
{
    [Theory]
    [InlineData("/api/v1/threads/thread-fixture-42759/messages", "/api/v1/threads/[redacted]")]
    [InlineData("/api/v1/chat/voice/session/conv-fixture-42759", "/api/v1/chat/voice/session/[redacted]")]
    public void RequestLogPath_RemovesThreadAndSessionIds(string path, string expected)
    {
        Assert.Equal(expected, RequestLogPath.Redact(new PathString(path)));
    }

    [Theory]
    [InlineData("/api/v1/chat")]
    [InlineData("/api/v1/chat/lab-exam")]
    [InlineData("/api/v1/lab-exams")]
    [InlineData("/api/v1/threads/thread-fixture-42759/messages")]
    [InlineData("/api/v1/foodai/analyze")]
    [InlineData("/api/v1/internal/vita/voice/v1/chat/completions")]
    public async Task AiRequest_UsesServerCorrelationInsteadOfClientProvidedIdentity(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Headers["X-Correlation-ID"] = "lucia.perez@example.invalid";
        var middleware = new CorrelationIdMiddleware(_ => Task.CompletedTask,
            NullLogger<CorrelationIdMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        var correlation = Assert.IsType<string>(context.Items["CorrelationId"]);
        Assert.True(Guid.TryParseExact(correlation, "N", out _));
        Assert.Equal(correlation, context.Response.Headers["X-Correlation-ID"].ToString());
    }
}
