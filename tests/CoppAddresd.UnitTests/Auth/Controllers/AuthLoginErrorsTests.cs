using System.Text.Json;
using CoppAddresd.Auth.Controllers;
using CoppAddresd.Auth.Exceptions;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace CoppAddresd.UnitTests.Auth.Controllers;

public sealed class AuthLoginErrorsTests
{
    [Theory]
    [InlineData("locked", "account_locked", "Tu cuenta está bloqueada temporalmente.")]
    [InlineData("wrong", null, "Credenciales inválidas. Te quedan 4 intentos.")]
    [InlineData("missing", null, "Credenciales inválidas")]
    public async Task Login_OnlyLockoutIncludesStableCode(string failure, string? expectedCode, string message)
    {
        var auth = Substitute.For<IAuthService>();
        var request = new LoginRequest { Email = "patient@example.test", Password = "unused", Application = "app" };
        auth.LoginAsync(request, default).Returns(_ => failure switch
        {
            "locked" => Task.FromException<TokenResult?>(new AccountLockedException(message)),
            "wrong" => Task.FromException<TokenResult?>(new InvalidOperationException(message)),
            _ => Task.FromResult<TokenResult?>(null),
        });
        var controller = new AuthController(auth, Substitute.For<IOtpService>(), Substitute.For<IHostEnvironment>());

        var result = Assert.IsType<UnauthorizedObjectResult>((await controller.Login(request, default)).Result);
        var body = JsonSerializer.SerializeToElement(result.Value);

        Assert.Equal(401, result.StatusCode);
        Assert.Equal(message, body.GetProperty("message").GetString());
        if (expectedCode is null)
            Assert.False(body.TryGetProperty("code", out _));
        else
            Assert.Equal(expectedCode, body.GetProperty("code").GetString());
    }
}
