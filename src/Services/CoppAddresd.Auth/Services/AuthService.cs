using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Exceptions;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Models;
using CoppAddresd.Auth.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Auth.Services;

public class AuthService : IAuthService
{
    /// <summary>Días que se conservan los datos tras pedir la eliminación.</summary>
    public const int AccountRetentionDays = 90;

    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly ITokenService _tokenService;
    private readonly IPermissionService _permissionService;
    private readonly IPatientLookupService _patientLookup;
    private readonly IPatientAccessGuard _patientAccessGuard;
    private readonly AuthDbContext _dbContext;
    private readonly JwtSettings _jwtSettings;
    private readonly AccountDeletionSettings _accountDeletionSettings;
    private readonly ILogger<AuthService> _logger;
    private readonly IOptions<AuthSettings> _authSettings;

    public AuthService(
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        ITokenService tokenService,
        IPermissionService permissionService,
        IPatientLookupService patientLookup,
        IPatientAccessGuard patientAccessGuard,
        AuthDbContext dbContext,
        IOptions<JwtSettings> jwtSettings,
        IOptions<AccountDeletionSettings> accountDeletionSettings,
        ILogger<AuthService> logger,
        IOptions<AuthSettings> authSettings
    )
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _tokenService = tokenService;
        _permissionService = permissionService;
        _patientLookup = patientLookup;
        _patientAccessGuard = patientAccessGuard;
        _dbContext = dbContext;
        _jwtSettings = jwtSettings.Value;
        _accountDeletionSettings = accountDeletionSettings.Value;
        _logger = logger;
        _authSettings = authSettings;
    }

    /// <summary>
    /// Resuelve el usuario por correo (staff/ERP) o por número de identificación
    /// (pacientes, app móvil) viajando por <c>app.patient_profiles</c>.
    /// </summary>
    private async Task<ApplicationUser?> ResolveUserAsync(
        LoginRequest request,
        CancellationToken ct
    )
    {
        if (!string.IsNullOrWhiteSpace(request.DocumentNumber))
        {
            if (!_authSettings.Value.LegacyPatientIdentityEnabled)
                return null;

            var patient = await _patientLookup.FindByDocumentNumberAsync(
                request.DocumentNumber,
                ct
            );
            if (patient?.UserId is Guid userId)
            {
                return await _userManager.FindByIdAsync(userId.ToString());
            }

            _logger.LogWarning("Login failed: no user linked to supplied document");
            return null;
        }

        if (string.IsNullOrWhiteSpace(request.Email))
        {
            _logger.LogWarning("Login failed: neither email nor document provided");
            return null;
        }

        var user = await _userManager.FindByEmailAsync(request.Email);
        if (user is null)
        {
            _logger.LogWarning("Login failed: user not found for supplied email");
        }
        return user;
    }

    public async Task<TokenResult?> LoginAsync(LoginRequest request, CancellationToken ct = default)
    {
        var user = await ResolveUserAsync(request, ct);

        if (user is null)
        {
            _logger.LogWarning("Login failed: user not found for identifier");
            return null;
        }

        if (!user.IsActive)
        {
            _logger.LogWarning("Login failed: user {UserId} is disabled", user.Id);
            return null;
        }

        // Un paciente con perfil explícitamente "Inactivo" no puede entrar a la
        // app móvil. El staff no tiene perfil de paciente, así que no se afecta.
        if (await _patientAccessGuard.IsBlockedAsync(user.Id, ct))
        {
            _logger.LogWarning(
                "Login failed: patient profile for user {UserId} is inactive",
                user.Id
            );
            return null;
        }

        var result = await _signInManager.CheckPasswordSignInAsync(
            user,
            request.Password,
            lockoutOnFailure: true
        );

        if (!result.Succeeded)
        {
            if (result.IsLockedOut)
            {
                var lockoutEnd = await _userManager.GetLockoutEndDateAsync(user);
                var minutes = lockoutEnd is { } end
                    ? Math.Max(1, (int)Math.Ceiling((end - DateTimeOffset.UtcNow).TotalMinutes))
                    : 15;
                _logger.LogWarning("Login failed: user {UserId} is locked out", user.Id);
                throw new AccountLockedException(
                    $"Tu cuenta está bloqueada temporalmente por intentos fallidos. Podrás entrar en {minutes} minuto{(minutes == 1 ? "" : "s")} o restablece tu contraseña."
                );
            }

            var failed = await _userManager.GetAccessFailedCountAsync(user);
            var max = _userManager.Options.Lockout.MaxFailedAccessAttempts;
            var remaining = Math.Max(0, max - failed);
            _logger.LogWarning("Login failed: invalid password for user {UserId}", user.Id);
            throw new InvalidOperationException(
                remaining > 0
                    ? $"Credenciales inválidas. Te quedan {remaining} intento{(remaining == 1 ? "" : "s")} antes de que la cuenta se bloquee 15 minutos."
                    : "Credenciales inválidas. La cuenta se bloqueó temporalmente por intentos fallidos."
            );
        }

        // La aplicación del login determina el `aud` del token. El acceso se
        // resuelve explícitamente por UserApplication: roles y permisos no
        // determinan a qué aplicaciones puede entrar el usuario.
        var application = await _dbContext
            .Applications.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Code == request.Application, ct);

        if (application is null || !application.IsActive)
        {
            _logger.LogWarning(
                "Login failed: application {Application} not found or inactive for user {UserId}",
                request.Application,
                user.Id
            );
            return null;
        }

        var access = await _dbContext
            .UserApplications.AsNoTracking()
            .SingleOrDefaultAsync(
                ua => ua.UserId == user.Id && ua.ApplicationId == application.Id,
                ct
            );

        if (access is null || access.IsSuspended)
        {
            _logger.LogWarning(
                "Login failed: user {UserId} has no access to application {Application}",
                user.Id,
                application.Code
            );
            return null;
        }

        var roles = await _userManager.GetRolesAsync(user);
        var mfa = false;
        if (application.Code == "erp")
        {
            var restrictions = await Security.ErpRoleRestrictions.ResolveAsync(_dbContext, user.Id, roles, ct);
            if (restrictions.ReadOnly && !roles.Contains("Auditor"))
                roles.Add("Auditor");
            if (restrictions.RequiresMfa(_authSettings.Value)
                || (restrictions.IsAdministrative && request.AuthenticatorCode is not null))
            {
                if (!await VerifyAuthenticatorAsync(user, request.AuthenticatorCode))
                    return null;
                mfa = true;
            }
        }

        // Permisos actuales (directos + via rol) al momento del login: se emiten
        // como claims en el access token para que la autorización no consulte BD.
        var permissions = await _permissionService.GetUserAllPermissionCodesAsync(user.Id, ct);
        var accessToken = _tokenService.GenerateAccessToken(
            user,
            roles,
            application.Code,
            permissions,
            access.SessionVersion,
            mfa
        );
        var refreshToken = await _tokenService.GenerateRefreshTokenAsync(
            user.Id,
            application.Id,
            ct,
            access.SessionVersion
        );

        _logger.LogInformation(
            "User {UserId} logged in successfully to application {Application}",
            user.Id,
            application.Code
        );

        return new TokenResult(
            AccessToken: accessToken,
            RefreshToken: refreshToken,
            TokenType: "Bearer",
            ExpiresIn: _jwtSettings.AccessTokenExpirationMinutes * 60
        );
    }

    private async Task<bool> VerifyAuthenticatorAsync(ApplicationUser user, string? code)
    {
        if (!await _userManager.GetTwoFactorEnabledAsync(user) || code is null)
            return false;

        if (!await _userManager.VerifyTwoFactorTokenAsync(user, TokenOptions.DefaultAuthenticatorProvider, code))
        {
            await _userManager.AccessFailedAsync(user);
            return false;
        }

        var previous = await _userManager.GetAuthenticationTokenAsync(user, "ErpMfa", "RecentCodes");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var recent = (previous ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Where(entry => long.TryParse(entry.Split(':')[0], out var issued) && now - issued < 180)
            .ToList();
        if (recent.Any(entry => entry.EndsWith(":" + code, StringComparison.Ordinal)))
            return false;

        recent.Add($"{now}:{code}");
        // El sello de concurrencia de Identity impide consumir el mismo código simultáneamente.
        if (!(await _userManager.SetAuthenticationTokenAsync(user, "ErpMfa", "RecentCodes", string.Join(',', recent))).Succeeded)
            return false;

        return (await _userManager.ResetAccessFailedCountAsync(user)).Succeeded;
    }

    public async Task<TokenResult?> RefreshAsync(
        string refreshToken,
        CancellationToken ct = default,
        string? application = null
    )
    {
        var storedToken = await _dbContext
            .RefreshTokens.Include(rt => rt.User)
            .Include(rt => rt.Application)
            .FirstOrDefaultAsync(rt => rt.Token == refreshToken, ct);

        if (storedToken is null)
        {
            _logger.LogWarning("Refresh failed: token not found");
            return null;
        }

        if (!storedToken.IsActive)
        {
            _logger.LogWarning(
                "Refresh failed: token is not active (expired or revoked) for user {UserId}",
                storedToken.UserId
            );
            return null;
        }

        if (!storedToken.User.IsActive)
        {
            _logger.LogWarning("Refresh failed: user {UserId} is disabled", storedToken.UserId);
            return null;
        }

        // Se evalúa ANTES de la reclamación atómica: un paciente inactivo no
        // debe quemar (rotar) su refresh token ni recibir tokens nuevos.
        if (await _patientAccessGuard.IsBlockedAsync(storedToken.UserId, ct))
        {
            _logger.LogWarning(
                "Refresh failed: patient profile for user {UserId} is inactive",
                storedToken.UserId
            );
            return null;
        }

        // El refresh conserva la aplicación con la que se emitió el token
        // original: el nuevo access token mantiene el mismo `aud`.
        if (
            storedToken.Application is null
            || !storedToken.Application.IsActive
            || (
                application is not null
                && !string.Equals(
                    storedToken.Application.Code,
                    application,
                    StringComparison.OrdinalIgnoreCase
                )
            )
        )
        {
            _logger.LogWarning(
                "Refresh failed: token {TokenId} has no valid application binding",
                storedToken.Id
            );
            return null;
        }

        var access = await _dbContext
            .UserApplications.AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.UserId == storedToken.UserId && x.ApplicationId == storedToken.ApplicationId,
                ct
            );
        if (
            access is null
            || access.IsSuspended
            || access.SessionVersion != storedToken.ApplicationSessionVersion
        )
            return null;

        var roles = await _userManager.GetRolesAsync(storedToken.User);
        if (storedToken.Application.Code == "erp")
        {
            var restrictions = await Security.ErpRoleRestrictions.ResolveAsync(_dbContext, storedToken.UserId, roles, ct);
            if (restrictions.RequiresMfa(_authSettings.Value))
                return null;
            if (restrictions.ReadOnly && !roles.Contains("Auditor"))
                roles.Add("Auditor");
        }

        // Reclamación ATÓMICA del token: un solo UPDATE condicional revoca el
        // token SI y SOLO SI aún no fue usado (REQ-REFRESH-01). Dos solicitudes
        // concurrentes con el mismo token compiten por este UPDATE: solo una
        // gana (affected == 1); la perdedora (affected == 0) ve que el token ya
        // fue reclamado y se rechaza SIN emitir una nueva familia. Antes era un
        // check-then-act (IsActive leído antes de escribir) que permitía minting
        // múltiple ante replay concurrente de un token robado.
        var claimed = await _dbContext
            .RefreshTokens.Where(rt => rt.Token == refreshToken && rt.RevokedAt == null)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(rt => rt.RevokedAt, DateTime.UtcNow),
                ct
            );

        if (claimed == 0)
        {
            _logger.LogWarning(
                "Refresh failed: token already claimed (concurrent rotation or replay) for user {UserId}",
                storedToken.UserId
            );
            return null;
        }

        // Espejo del tracker: el UPDATE batch no toca la entidad tracked; sin
        // esto, SaveChangesAsync reescribiría RevokedAt = null y revertiría la
        // reclamación. El valor escrito coincide con el del batch (idempotente).
        storedToken.RevokedAt = DateTime.UtcNow;

        var newRefreshToken = await _tokenService.GenerateRefreshTokenAsync(
            storedToken.UserId,
            storedToken.ApplicationId,
            ct,
            access.SessionVersion
        );
        storedToken.ReplacedByTokenId = (
            await _dbContext.RefreshTokens.FirstOrDefaultAsync(
                rt => rt.Token == newRefreshToken,
                ct
            )
        )?.Id;

        await _dbContext.SaveChangesAsync(ct);

        // Re-cálculo de permisos en cada refresh: el nuevo access token refleja
        // el estado ACTUAL (no copia claims del token anterior).
        var permissions = await _permissionService.GetUserAllPermissionCodesAsync(
            storedToken.UserId,
            ct
        );
        var newAccessToken = _tokenService.GenerateAccessToken(
            storedToken.User,
            roles,
            storedToken.Application.Code,
            permissions,
            access.SessionVersion
        );

        _logger.LogInformation(
            "Refreshed tokens for user {UserId} (application {Application})",
            storedToken.UserId,
            storedToken.Application.Code
        );

        return new TokenResult(
            AccessToken: newAccessToken,
            RefreshToken: newRefreshToken,
            TokenType: "Bearer",
            ExpiresIn: _jwtSettings.AccessTokenExpirationMinutes * 60
        );
    }

    public async Task<Guid?> GetUserIdByRefreshTokenAsync(
        string refreshToken,
        CancellationToken ct = default,
        string? application = null
    )
    {
        var storedToken = await _dbContext
            .RefreshTokens.AsNoTracking()
            .FirstOrDefaultAsync(
                rt =>
                    rt.Token == refreshToken
                    && (
                        application == null
                        || (rt.Application != null && rt.Application.Code == application)
                    ),
                ct
            );

        if (storedToken is null || !storedToken.IsActive)
        {
            return null;
        }

        return storedToken.UserId;
    }

    public async Task<string?> GetRefreshTokenApplicationCodeAsync(
        string refreshToken,
        CancellationToken ct = default
    )
    {
        var storedToken = await _dbContext
            .RefreshTokens.AsNoTracking()
            .Include(rt => rt.Application)
            .FirstOrDefaultAsync(rt => rt.Token == refreshToken, ct);

        if (storedToken is null || !storedToken.IsActive)
        {
            return null;
        }

        return storedToken.Application?.Code;
    }

    public async Task<bool> LogoutAsync(
        Guid userId,
        CancellationToken ct = default,
        string? application = null
    )
    {
        if (application is null or "erp")
        {
            await _dbContext.UserApplications
                .Where(x => x.UserId == userId && x.Application.Code == "erp")
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SessionVersion, x => x.SessionVersion + 1), ct);
        }

        var activeTokens = await _dbContext
            .RefreshTokens.Where(rt =>
                rt.UserId == userId
                && rt.RevokedAt == null
                && (
                    application == null
                    || (rt.Application != null && rt.Application.Code == application)
                )
            )
            .ToListAsync(ct);

        foreach (var token in activeTokens)
        {
            token.RevokedAt = DateTime.UtcNow;
        }

        await _dbContext.SaveChangesAsync(ct);

        _logger.LogInformation(
            "User {UserId} logged out, revoked {Count} refresh tokens",
            userId,
            activeTokens.Count
        );

        return true;
    }

    /// <summary>
    /// Define la PRIMERA contraseña de una cuenta OTP (solo si aún no tiene
    /// una). Para pacientes provisionados por verify-otp desde la APP móvil.
    /// </summary>
    public async Task<(bool Success, string? Error)> SetFirstPasswordAsync(
        Guid userId,
        ChangePasswordRequest request,
        CancellationToken ct = default
    )
    {
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return (false, "Usuario no encontrado");
        }

        if (await _userManager.HasPasswordAsync(user))
        {
            return (false, "Tu cuenta ya tiene una contraseña establecida");
        }

        var token = await _userManager.GeneratePasswordResetTokenAsync(user);
        var result = await _userManager.ResetPasswordAsync(user, token, request.NewPassword);
        if (!result.Succeeded)
        {
            var errors = string.Join(", ", result.Errors.Select(e => e.Description));
            _logger.LogWarning(
                "First password set failed for user {UserId}: {Errors}",
                userId,
                errors
            );
            return (false, errors);
        }

        await _userManager.UpdateSecurityStampAsync(user);
        _logger.LogInformation("First password set for user {UserId}", userId);
        return (true, null);
    }

    public async Task<(
        bool Success,
        string? Error,
        DateTime? PurgeAfter
    )> RequestAccountDeletionAsync(Guid userId, string application, CancellationToken ct = default)
    {
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return (false, "Usuario no encontrado", null);
        }

        var app = await _dbContext.Applications.FirstOrDefaultAsync(a => a.Code == application, ct);
        var access = app is null
            ? null
            : await _dbContext.UserApplications.FirstOrDefaultAsync(
                ua => ua.UserId == userId && ua.ApplicationId == app.Id,
                ct
            );
        if (app is null || access is null)
        {
            return (false, "La cuenta no tiene acceso a esta aplicación", null);
        }

        var now = DateTime.UtcNow;
        await using var tx = await _dbContext.Database.BeginTransactionAsync(ct);
        access.IsSuspended = true;
        access.SessionVersion++;

        // Si conserva acceso a otra aplicación (p. ej. ERP) la cuenta global sigue activa.
        var keepsOtherAccess = await _dbContext.UserApplications.AnyAsync(
            ua => ua.UserId == userId && ua.ApplicationId != app.Id && !ua.IsSuspended,
            ct
        );

        var tokens = await _dbContext
            .RefreshTokens.Where(rt =>
                rt.UserId == userId
                && rt.RevokedAt == null
                && (!keepsOtherAccess || rt.ApplicationId == app.Id)
            )
            .ToListAsync(ct);
        foreach (var token in tokens)
        {
            token.RevokedAt = now;
        }

        if (!keepsOtherAccess)
        {
            user.IsActive = false;
            user.DeletionRequestedAt ??= now;
            user.PurgeAfter ??= now.AddDays(AccountRetentionDays);
            user.UpdatedAt = now;

            // Esquema ajeno (app.*): SQL crudo, mismo patrón que PatientLookupService.
            // Soft delete del perfil (los datos siguen en BD durante la retención, pero
            // el paciente sale de los listados) y fin de las notificaciones push.
            await _dbContext.Database.ExecuteSqlRawAsync(
                "UPDATE app.patient_profiles SET deleted_at = {0}, updated_at = {0} WHERE user_id = {1} AND deleted_at IS NULL",
                [now, userId],
                ct
            );
            await _dbContext.Database.ExecuteSqlRawAsync(
                "DELETE FROM app.device_tokens WHERE user_id = {0}",
                [userId],
                ct
            );
        }

        await _dbContext.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        _logger.LogInformation(
            "Account deletion requested for user {UserId} (app {Application}, global={Global}, purge after {PurgeAfter})",
            userId,
            application,
            !keepsOtherAccess,
            user.PurgeAfter
        );

        return (true, null, user.PurgeAfter);
    }

    public async Task<AccountDeletionHandoffResponse?> CreateAccountDeletionHandoffAsync(
        Guid userId,
        string application,
        CancellationToken ct = default
    )
    {
        var access = await _dbContext
            .UserApplications.Include(ua => ua.Application)
            .Include(ua => ua.User)
            .AsNoTracking()
            .SingleOrDefaultAsync(
                ua => ua.UserId == userId && ua.Application.Code == application,
                ct
            );
        if (
            access is null
            || access.IsSuspended
            || !access.Application.IsActive
            || !access.User.IsActive
        )
        {
            return null;
        }

        // 256 bits aleatorios: el código viaja en la URL, así que solo se guarda su hash.
        // TTL holgado por defecto (600 s): la web tarda en cargar en redes móviles.
        // Mínimo defensivo: un HandoffSeconds mal configurado no debe crear códigos ya expirados.
        var handoffSeconds = Math.Max(30, _accountDeletionSettings.HandoffSeconds);
        var code = AccountDeletionSecrets.NewSecret();
        _dbContext.AccountDeletionHandoffs.Add(
            new AccountDeletionHandoff
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                ApplicationId = access.ApplicationId,
                CodeHash = AccountDeletionSecrets.Hash(code),
                ExpiresAt = DateTime.UtcNow.AddSeconds(handoffSeconds),
            }
        );
        await _dbContext.SaveChangesAsync(ct);

        return new AccountDeletionHandoffResponse(code, handoffSeconds);
    }

    public async Task<(bool Success, string? Error)> ChangePasswordAsync(
        Guid userId,
        ChangePasswordRequest request,
        CancellationToken ct = default
    )
    {
        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return (false, "Usuario no encontrado");
        }

        var result = await _userManager.ChangePasswordAsync(
            user,
            request.CurrentPassword,
            request.NewPassword
        );
        if (!result.Succeeded)
        {
            var errors = string.Join(", ", result.Errors.Select(e => e.Description));
            _logger.LogWarning(
                "Password change failed for user {UserId}: {Errors}",
                userId,
                errors
            );
            return (false, errors);
        }

        await _userManager.UpdateSecurityStampAsync(user);

        var activeTokens = await _dbContext
            .RefreshTokens.Where(rt => rt.UserId == userId && rt.RevokedAt == null)
            .ToListAsync(ct);

        foreach (var token in activeTokens)
        {
            token.RevokedAt = DateTime.UtcNow;
        }

        await _dbContext.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Password changed for user {UserId}, all tokens invalidated",
            userId
        );

        return (true, null);
    }

    /// <summary>
    /// Fila de proyección para la consulta raw que resuelve el <c>user_id</c>
    /// vinculado a un número de documento en <c>app.patient_profiles</c>. El
    /// mapeo de columna se hace por nombre mediante el alias <c>AS "UserId"</c>.
    /// </summary>
    private sealed record PatientUserIdRow
    {
        public Guid UserId { get; set; }
    }
}
