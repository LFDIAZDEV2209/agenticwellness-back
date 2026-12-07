using CoppAddresd.Application.Features.LegalDocuments;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using CoppAddresd.Application.Interfaces;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

sealed class FixturePlanAuth
{
    internal static readonly Guid AppUser = new("71e0e3ce-8d21-4bfa-b20e-3f14b7ad6a01");
    internal static readonly Guid UnlinkedAppUser = new("71e0e3ce-8d21-4bfa-b20e-3f14b7ad6a05");
    internal static readonly Guid ErpUser = new("71e0e3ce-8d21-4bfa-b20e-3f14b7ad6a02");
    internal static readonly Guid Reviewer = new("14900000-0000-4000-8000-000000000010");
    internal static readonly Guid IneligibleReviewer = new("14900000-0000-4000-8000-000000000011");
    internal static readonly Guid ExerciseReviewer = new("14900000-0000-4000-8000-000000000012");
    internal static readonly Guid LegalReviewer = new("14900000-0000-4000-8000-000000000013");
    private static readonly Guid AdminUser = new("71e0e3ce-8d21-4bfa-b20e-3f14b7ad6a04");
    private static readonly Guid UnassignedUser = new("71e0e3ce-8d21-4bfa-b20e-3f14b7ad6a03");
    private readonly SymmetricSecurityKey _key = new(RandomNumberGenerator.GetBytes(32));

    public void Configure(IServiceCollection services)
    {
        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new()
            {
                ValidIssuer = "motor365-test",
                ValidAudiences = ["app", "erp"],
                IssuerSigningKey = _key,
                ValidateIssuerSigningKey = true
            };
        });
        services.AddAuthorizationBuilder().AddPolicy(CoppAddresd.Api.Controllers.Motor365PlanController.PatientWritePolicy,
            p => p.RequireAuthenticatedUser().RequireClaim("aud", "app"));
        services.AddHttpContextAccessor();
        services.AddScoped<IPatientScopeActor, FixturePlanActor>();
    }

    internal static Guid ActorId(string client) => client switch
    {
        "app" => AppUser,
        "app-unlinked" => UnlinkedAppUser,
        "erp-admin" => AdminUser,
        "erp-unassigned" => UnassignedUser,
        "erp-content-reviewer" => Reviewer,
        "erp-content-reviewer-ineligible" => IneligibleReviewer,
        "erp-exercise-reviewer" => ExerciseReviewer,
        "erp-legal-reviewer" => LegalReviewer,
        _ => ErpUser,
    };

    public string Token(string client)
    {
        var isApp = client is "app" or "app-unlinked";
        Claim[] claims = [new(JwtRegisteredClaimNames.Sub, ActorId(client).ToString()),
            new("allowed", client is "erp" or "erp-unassigned" ? "yes" : "no"),
            new(ClaimTypes.Role, client switch
            {
                "erp-admin" => "Admin",
                "erp-clinical-admin" or "erp-clinical-admin-assigned" => "clinical_admin",
                "erp-content-reviewer" or "erp-content-reviewer-ineligible" or "erp-exercise-reviewer" or "erp-legal-reviewer" => "content_reviewer",
                _ => isApp ? "Patient" : "coach",
            })];
        if (client == "erp-clinical-admin-assigned") claims = [.. claims, new("preview_assigned", "yes")];
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("motor365-test",
            isApp ? "app" : "erp", claims, expires: DateTime.UtcNow.AddMinutes(20),
            signingCredentials: new SigningCredentials(_key, SecurityAlgorithms.HmacSha256)));
    }
}

sealed class FixturePlanActor(IHttpContextAccessor http) : IPatientScopeActor
{
    public Guid? UserId => Guid.TryParse(http.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier),
        out var id) ? id : null;
    public bool IsAdmin => http.HttpContext?.User.IsInRole("Admin") == true;
    public Task<Guid?> ProfessionalIdAsync(CancellationToken ct) => Task.FromResult(UserId);
    public Task<bool> HasPermissionAsync(string permission, CancellationToken ct) =>
        Task.FromResult(
            (permission == "Program.Profile360View" && http.HttpContext?.User.HasClaim("preview_assigned", "yes") == true) ||
            ((permission is "Program.Profile360View" or "Program.Export" or "Wellness.View") &&
             (IsAdmin || http.HttpContext?.User.HasClaim("allowed", "yes") == true)));
}

sealed class FixturePatientScope(Func<Guid> patient, Func<Guid[]> cohort) : IPatientScopeStore
{
    public Task<Guid?> SelfPatientAsync(Guid userId, CancellationToken ct) =>
        Task.FromResult<Guid?>(userId == FixturePlanAuth.AppUser ? patient() : null);
    public IQueryable<Guid> VisiblePatients(Guid? professionalId, bool isAdmin) =>
        (isAdmin ? cohort() : professionalId == FixturePlanAuth.ErpUser ? new[] { patient() } : []).AsQueryable();
    public Task<bool> ContainsAsync(IQueryable<Guid> ids, Guid patientId, CancellationToken ct) =>
        Task.FromResult(ids.Contains(patientId));
    public Task<Guid?> OwnerAsync(PatientResource resource, Guid id, CancellationToken ct) =>
        throw new NotSupportedException();
    public Task<int> CountVisibleNutritionPlansAsync(Guid[] ids, IQueryable<Guid> patients, CancellationToken ct) =>
        throw new NotSupportedException();
}

// El alcance y la membresía usan producción. Los recibos legales son sintéticos.
sealed class FixtureAccountConsent : IAccountLegalConsentService
{
    public Task<AccountLegalConsentStatus> GetJourneyStatusAsync(Guid userId, string locale, CancellationToken ct) =>
        Task.FromResult(new AccountLegalConsentStatus(locale, true, []));
    public Task<AccountLegalConsentStatus> GetStatusAsync(Guid userId, string locale, CancellationToken ct) =>
        GetJourneyStatusAsync(userId, locale, ct);
    public Task<LegalConsentReceiptDto> AcceptAsync(Guid userId, AcceptAccountLegalDocument request,
        AccountLegalAcceptanceMetadata metadata, CancellationToken ct) => throw new NotSupportedException();
    public Task<LegalConsentReceiptDto> AcceptJourneyAsync(Guid userId, AcceptAccountLegalDocument request,
        AccountLegalAcceptanceMetadata metadata, CancellationToken ct) => throw new NotSupportedException();
}

sealed class FixtureMotorActor(IHttpContextAccessor http, IPatientScopeActor actor)
    : CoppAddresd.Application.Features.Motor365.IMotor365Actor
{
    public Guid? UserId => actor.UserId;
    public bool IsApp => http.HttpContext?.User.HasClaim("aud", "app") == true;
}
