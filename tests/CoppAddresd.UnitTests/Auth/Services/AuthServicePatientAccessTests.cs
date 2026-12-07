using System.Security.Claims;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Models;
using CoppAddresd.Auth.Services;
using CoppAddresd.Auth.Security;
using Microsoft.EntityFrameworkCore;
using CoppAddresd.UnitTests.Auth.TestDoubles;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using AuthApplication = CoppAddresd.Auth.Entities.Application;

namespace CoppAddresd.UnitTests.Auth.Services;

/// <summary>
/// Enforcement del bloqueo por estado del paciente en <see cref="AuthService"/>:
/// con el guard reportando un perfil "Inactivo", el login se corta antes de
/// verificar la contraseña y el refresh antes de rotar el token. Un usuario sin
/// perfil inactivo (staff) inicia sesión con normalidad.
/// </summary>
public sealed class AuthServicePatientAccessTests
{
    private const string RefreshTokenValue = "refresh-token-1";

    private sealed class Seed
    {
        public AuthDbContext Db { get; }
        public ApplicationUser User { get; }
        public AuthApplication App { get; }
        public RefreshToken? StoredToken { get; }

        public Seed(bool withRefreshToken = false, AuthDbContext? db = null)
        {
            Db = db ?? IdentityTestDoubles.CreateInMemoryDbContext();

            User = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "patient@demo.com",
                Email = "patient@demo.com",
                FirstName = "Patient",
                LastName = "Demo",
                IsActive = true,
            };

            App = new AuthApplication
            {
                Id = Guid.NewGuid(),
                Code = "app",
                Name = "App móvil",
                IsActive = true,
            };

            Db.Users.Add(User);
            Db.Applications.Add(App);
            Db.UserApplications.Add(
                new UserApplication
                {
                    UserId = User.Id,
                    User = User,
                    ApplicationId = App.Id,
                    Application = App,
                    IsSuspended = false,
                    SessionVersion = 0,
                }
            );

            if (withRefreshToken)
            {
                StoredToken = new RefreshToken
                {
                    Id = Guid.NewGuid(),
                    UserId = User.Id,
                    ApplicationId = App.Id,
                    Token = RefreshTokenValue,
                    ExpiresAt = DateTime.UtcNow.AddDays(7),
                    CreatedAt = DateTime.UtcNow,
                    User = User,
                    Application = App,
                };
                Db.RefreshTokens.Add(StoredToken);
            }

            Db.SaveChanges();
        }
    }

    private static AuthService CreateAuthService(
        Seed seed,
        IPatientAccessGuard guard,
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        ITokenService tokenService,
        IPermissionService permissionService,
        ILogger<AuthService>? logger = null,
        AuthSettings? authSettings = null,
        IPatientLookupService? patientLookup = null
    ) =>
        new(
            userManager,
            signInManager,
            tokenService,
            permissionService,
            patientLookup ?? Substitute.For<IPatientLookupService>(),
            guard,
            seed.Db,
            Options.Create(new JwtSettings { AccessTokenExpirationMinutes = 15 }),
            Options.Create(new AccountDeletionSettings()),
            logger ?? NullLogger<AuthService>.Instance,
            Options.Create(authSettings ?? new AuthSettings())
        );

    [Theory]
    [InlineData("unmatched-person@example.test", null)]
    [InlineData(null, "SYNTHETIC-DOCUMENT-170")]
    public async Task LoginAsync_IdentificadorNoEncontrado_NoLoEscribeEnLogs(string? email, string? document)
    {
        var seed = new Seed();
        var users = IdentityTestDoubles.CreateUserManager(seed.User);
        var log = new RecordingLogger<AuthService>();
        var service = CreateAuthService(seed, Substitute.For<IPatientAccessGuard>(), users,
            IdentityTestDoubles.CreateSignInManager(users), Substitute.For<ITokenService>(),
            Substitute.For<IPermissionService>(), log);

        var result = await service.LoginAsync(new LoginRequest
        {
            Email = email,
            DocumentNumber = document,
            Password = "Synthetic!Pass2026",
            Application = "app"
        });

        Assert.Null(result);
        Assert.NotEmpty(log.Messages);
        Assert.DoesNotContain(log.Messages, message => message.Contains(email ?? document!, StringComparison.Ordinal));
    }

    [Fact]
    public async Task LoginAsync_PacienteInactivo_DevuelveNullYNoEmiteTokens()
    {
        var seed = new Seed();
        var guard = Substitute.For<IPatientAccessGuard>();
        guard.IsBlockedAsync(seed.User.Id, Arg.Any<CancellationToken>()).Returns(true);
        var userManager = IdentityTestDoubles.CreateUserManager(seed.User);
        userManager.FindByEmailAsync(seed.User.Email!).Returns(seed.User);
        var signInManager = IdentityTestDoubles.CreateSignInManager(userManager);
        var tokenService = Substitute.For<ITokenService>();
        var authService = CreateAuthService(
            seed,
            guard,
            userManager,
            signInManager,
            tokenService,
            Substitute.For<IPermissionService>()
        );

        var result = await authService.LoginAsync(
            new LoginRequest
            {
                Email = seed.User.Email,
                Password = "Whatever1!",
                Application = "app",
            }
        );

        Assert.Null(result);
        // El guard se consulta y el corte ocurre ANTES de verificar la contraseña.
        await guard.Received(1).IsBlockedAsync(seed.User.Id, Arg.Any<CancellationToken>());
        await signInManager
            .DidNotReceive()
            .CheckPasswordSignInAsync(seed.User, Arg.Any<string>(), Arg.Any<bool>());
        tokenService
            .DidNotReceiveWithAnyArgs()
            .GenerateAccessToken(default!, default!, default!, default!);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("erp")]
    public async Task LoginAsync_CortePorCorreo_RechazaDocumentoAntesDeConsultarPaciente(string application)
    {
        var seed = new Seed();
        var users = IdentityTestDoubles.CreateUserManager(seed.User);
        var patientLookup = Substitute.For<IPatientLookupService>();
        var service = CreateAuthService(seed, Substitute.For<IPatientAccessGuard>(), users,
            IdentityTestDoubles.CreateSignInManager(users), Substitute.For<ITokenService>(),
            Substitute.For<IPermissionService>(),
            authSettings: new AuthSettings { LegacyPatientIdentityEnabled = false },
            patientLookup: patientLookup);

        var result = await service.LoginAsync(new LoginRequest
        {
            DocumentNumber = "SYNTHETIC-ID",
            Password = "Synthetic!Pass2026",
            Application = application,
        });

        Assert.Null(result);
        await patientLookup.DidNotReceiveWithAnyArgs().FindByDocumentNumberAsync(default!, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoginAsync_SinPerfilInactivo_EmiteTokens(bool legacyEnabled)
    {
        var seed = new Seed();
        var guard = Substitute.For<IPatientAccessGuard>(); // IsBlockedAsync => false
        var userManager = IdentityTestDoubles.CreateUserManager(seed.User);
        userManager.FindByEmailAsync(seed.User.Email!).Returns(seed.User);
        userManager.GetRolesAsync(seed.User).Returns(new List<string> { "Patient" });
        var signInManager = IdentityTestDoubles.CreateSignInManager(userManager);
        signInManager
            .CheckPasswordSignInAsync(seed.User, "Pass1!", true)
            .Returns(SignInResult.Success);
        var tokenService = Substitute.For<ITokenService>();
        tokenService
            .GenerateAccessToken(
                Arg.Any<ApplicationUser>(),
                Arg.Any<IEnumerable<string>>(),
                Arg.Any<string>(),
                Arg.Any<IEnumerable<string>>(),
                Arg.Any<long>()
            )
            .Returns("access-token");
        tokenService
            .GenerateRefreshTokenAsync(
                Arg.Any<Guid>(),
                Arg.Any<Guid?>(),
                Arg.Any<CancellationToken>(),
                Arg.Any<long>()
            )
            .Returns("new-refresh-token");
        var permissionService = Substitute.For<IPermissionService>();
        permissionService
            .GetUserAllPermissionCodesAsync(seed.User.Id, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<string>());
        var authService = CreateAuthService(
            seed,
            guard,
            userManager,
            signInManager,
            tokenService,
            permissionService,
            authSettings: new AuthSettings { LegacyPatientIdentityEnabled = legacyEnabled }
        );

        var result = await authService.LoginAsync(
            new LoginRequest
            {
                Email = seed.User.Email,
                Password = "Pass1!",
                Application = "app",
            }
        );

        Assert.NotNull(result);
        Assert.Equal("access-token", result!.AccessToken);
        Assert.Equal("new-refresh-token", result.RefreshToken);
    }

    [Theory]
    [InlineData(null, null, false, "access")]
    [InlineData(false, null, false, "access")]
    [InlineData(false, "123456", true, "mfa-access")]
    [InlineData(true, null, false, null)]
    [InlineData(true, "123456", false, null)]
    [InlineData(true, "123456", true, "mfa-access")]
    public async Task Kan155_LoginAdminRespetaConfiguracionMfa(
        bool? enforce, string? code, bool authenticatorVerified, string? expectedToken)
    {
        var seed = new Seed();
        seed.App.Code = "erp";
        await seed.Db.SaveChangesAsync();
        var users = IdentityTestDoubles.CreateUserManager(seed.User);
        users.FindByEmailAsync(seed.User.Email!).Returns(seed.User);
        users.GetRolesAsync(seed.User).Returns(new List<string> { "Admin" });
        users.GetTwoFactorEnabledAsync(seed.User).Returns(true);
        users.VerifyTwoFactorTokenAsync(seed.User, TokenOptions.DefaultAuthenticatorProvider, "123456")
            .Returns(authenticatorVerified);
        users.SetAuthenticationTokenAsync(seed.User, "ErpMfa", "RecentCodes", Arg.Any<string>())
            .Returns(IdentityResult.Success);
        users.ResetAccessFailedCountAsync(seed.User).Returns(IdentityResult.Success);

        var signIn = IdentityTestDoubles.CreateSignInManager(users);
        signIn.CheckPasswordSignInAsync(seed.User, "Synthetic!Pass2026", true).Returns(SignInResult.Success);
        var tokens = Substitute.For<ITokenService>();
        tokens.GenerateAccessToken(seed.User, Arg.Any<IEnumerable<string>>(), "erp",
            Arg.Any<IEnumerable<string>>(), 0, Arg.Any<bool>()).Returns(call => call.Arg<bool>() ? "mfa-access" : "access");
        var permissions = Substitute.For<IPermissionService>();
        permissions.GetUserAllPermissionCodesAsync(seed.User.Id, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<string>());
        var authSettings = enforce is { } enabled
            ? new AuthSettings { Mfa = new() { EnforceAdministrative = enabled } }
            : null;
        var service = CreateAuthService(seed, Substitute.For<IPatientAccessGuard>(), users, signIn, tokens, permissions,
            authSettings: authSettings);

        var result = await service.LoginAsync(new LoginRequest
        {
            Email = seed.User.Email,
            Password = "Synthetic!Pass2026",
            Application = "erp",
            AuthenticatorCode = code,
        });

        Assert.Equal(expectedToken, result?.AccessToken);
        tokens.Received(expectedToken is null ? 0 : 1).GenerateAccessToken(seed.User,
            Arg.Any<IEnumerable<string>>(), "erp", Arg.Any<IEnumerable<string>>(), 0, Arg.Any<bool>());
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task Kan155_ValidacionDeSesionAplicaFlagMfa(bool enforce, bool verified, bool expected)
    {
        var seed = new Seed();
        seed.App.Code = "erp";
        seed.User.SecurityStamp = "session-stamp";
        await seed.Db.SaveChangesAsync();
        var users = IdentityTestDoubles.CreateUserManager(seed.User);
        users.GetRolesAsync(seed.User).Returns(new List<string> { "Admin" });
        var validator = new CoppAddresd.Auth.Security.SecurityStampValidator(users, NullLogger<CoppAddresd.Auth.Security.SecurityStampValidator>.Instance, seed.Db,
            Options.Create(new AuthSettings { Mfa = new() { EnforceAdministrative = enforce } }));
        var identity = new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, seed.User.Id.ToString()), new("security_stamp", "session-stamp")], "test");
        if (verified)
            identity.AddClaim(new Claim("erp_mfa", "true"));

        Assert.Equal(expected, await validator.ValidateAsync(new ClaimsPrincipal(identity)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Kan155_RefreshAdminSoloSeBloqueaAlExigirMfa(bool enforce)
    {
        var (db, connection) = IdentityTestDoubles.CreateSqliteDbContext();
        await using var connectionLifetime = connection;
        await using var dbLifetime = db;
        await db.Database.EnsureCreatedAsync();
        var seed = new Seed(withRefreshToken: true, db: db);
        seed.App.Code = "erp";
        await db.SaveChangesAsync();
        var users = IdentityTestDoubles.CreateUserManager(seed.User);
        users.GetRolesAsync(seed.User).Returns(new List<string> { "Admin" });
        var tokens = Substitute.For<ITokenService>();
        tokens.GenerateRefreshTokenAsync(seed.User.Id, seed.App.Id, Arg.Any<CancellationToken>(), 0)
            .Returns("rotated");
        tokens.GenerateAccessToken(seed.User, Arg.Any<IEnumerable<string>>(), "erp",
            Arg.Any<IEnumerable<string>>(), 0, false).Returns("access");
        var permissions = Substitute.For<IPermissionService>();
        permissions.GetUserAllPermissionCodesAsync(seed.User.Id, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<string>());
        var service = CreateAuthService(seed, Substitute.For<IPatientAccessGuard>(), users,
            IdentityTestDoubles.CreateSignInManager(users), tokens, permissions,
            authSettings: new AuthSettings { Mfa = new() { EnforceAdministrative = enforce } });

        var result = await service.RefreshAsync(RefreshTokenValue);

        Assert.Equal(enforce ? null : "access", result?.AccessToken);
        Assert.Equal(enforce ? null : "rotated", result?.RefreshToken);
        Assert.Equal(!enforce, seed.StoredToken!.RevokedAt.HasValue);
    }

    [Fact]
    public async Task RefreshAsync_PacienteInactivo_NoRotaElTokenNiEmiteTokens()
    {
        var seed = new Seed(withRefreshToken: true);
        var guard = Substitute.For<IPatientAccessGuard>();
        guard.IsBlockedAsync(seed.User.Id, Arg.Any<CancellationToken>()).Returns(true);
        var userManager = IdentityTestDoubles.CreateUserManager(seed.User);
        var tokenService = Substitute.For<ITokenService>();
        var authService = CreateAuthService(
            seed,
            guard,
            userManager,
            IdentityTestDoubles.CreateSignInManager(userManager),
            tokenService,
            Substitute.For<IPermissionService>()
        );

        var result = await authService.RefreshAsync(RefreshTokenValue);

        Assert.Null(result);
        // El token no se revoca (no se quema) y no se emite uno nuevo.
        Assert.Null(seed.StoredToken!.RevokedAt);
        Assert.Null(seed.StoredToken.ReplacedByTokenId);
        await tokenService
            .DidNotReceiveWithAnyArgs()
            .GenerateRefreshTokenAsync(default, default, default, default);
    }
}
