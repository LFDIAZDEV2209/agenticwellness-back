using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoppAddresd.Domain.Wellness365;
using Microsoft.Extensions.Options;

namespace CoppAddresd.Application.Features.Motor365;

public sealed class Motor365ContentReviewOptions
{
    public bool Enabled { get; init; }
    public List<MotorReviewerRule> Matrix { get; init; } = [];
}

public sealed class MotorReviewerRule
{
    public string Area { get; init; } = "";
    public Guid OrganizationId { get; init; }
    public Guid ProfessionalTypeId { get; init; }
    public Guid StateId { get; init; }
    public string LicenseType { get; init; } = "";
}

public sealed record MotorReviewerLicense(Guid Id, Guid OrganizationId, Guid? ProfessionalTypeId,
    Guid? StateId, string Type, string Number, DateOnly? IssuedAt, DateOnly ExpiresAt);

public interface IMotor365ContentStore
{
    Task<Motor365ParameterDraft?> FindAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<Motor365ParameterDraft>> ListAsync(DateTimeOffset? before, CancellationToken ct);
    Task<IReadOnlyList<Motor365ParameterDraft>> PublishedAsync(CancellationToken ct);
    Task<IReadOnlyList<Motor365ParameterDraft>> PublishedContentAsync(string kind, CancellationToken ct);
    Task<bool> HasPublishedAsync(CancellationToken ct);
    Task<IReadOnlyList<MotorReviewerLicense>> VerifiedLicensesAsync(Guid userId, CancellationToken ct);
    void Add(Motor365ParameterDraft draft);
}

public sealed record MotorApproveDraft(string Hash, DateTimeOffset ValidUntil, string? Notes);
public sealed record MotorRevokeDraft(string Reason);
public sealed record MotorDraftApproval(Guid ReviewerId, string LicenseNumber, DateTimeOffset ApprovedAt,
    DateTimeOffset ValidUntil, string? Notes);
public sealed record MotorDraftRevocation(Guid RevokedBy, DateTimeOffset RevokedAt, string Reason);
public sealed record MotorDraftView(Guid Id, string Area, string EngineVersion, int BaseVersion, string Hash, JsonElement Parameters,
    Guid CreatedBy, DateTimeOffset CreatedAt, string Reason, string Status, MotorDraftApproval? Approval, int? PublishedVersion,
    DateTimeOffset? PublishedAt, Guid? PublishedBy, MotorDraftRevocation? Revocation, string ContentKind)
{
    public bool MayApprove { get; init; }
}
public sealed record MotorStageContent(JsonElement Payload, string Reason, int ExpectedVersion);
public sealed record MotorContentVersion(int Version, JsonElement Content);
public sealed record MotorLegalNotices(string State, int? Version, IReadOnlyDictionary<string, WellnessText>? Notices);
public sealed record MotorServingCatalogs(WellnessFoodCatalog? Food, WellnessExerciseCatalog? Exercise,
    IReadOnlyDictionary<string, int>? Versions = null, IReadOnlyList<string>? Unavailable = null)
{
    public bool Governed => Versions is { Count: > 0 } || Unavailable is { Count: > 0 };
}

public sealed class Motor365ContentPublication(IMotor365ContentStore content, IMotor365Store parameters,
    IMotor365Actor actor, TimeProvider clock, IOptions<Motor365ContentReviewOptions> options)
{
    public const string Area = "nutrition";
    public const string Unavailable = "content_review_unavailable";
    private Guid User => actor.UserId is { } id && !actor.IsApp ? id : throw new MotorException("forbidden");
    public bool Enabled => options.Value.Enabled;

    // Una vez publicado contenido gobernado, desactivar la interfaz no reactiva la escritura anterior.
    public async Task<bool> LegacyWriteBlockedAsync(CancellationToken ct) =>
        Enabled || await content.HasPublishedAsync(ct);

    public Task<MotorDraftView> StageAsync(MotorParamsInput input, CancellationToken ct) =>
        parameters.InTransactionAsync(true, async token =>
        {
            RequireEnabled();
            var user = User;
            var active = MotorParameterVersions.Dto(await parameters.FindParamsAsync(null, token));
            if (input.ExpectedVersion != active.ParamsVersion) throw new MotorException("version_conflict");
            if (input.Params.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Length > 500)
                throw new MotorException("invalid_parameters");
            var node = JsonSerializer.SerializeToNode(active.Params, JsonSerializerOptions.Web)!.AsObject();
            MotorParameterVersions.Apply(node, JsonNode.Parse(input.Params.GetRawText())!.AsObject());
            var json = JsonSerializer.Serialize(MotorParameterVersions.Parse(node), JsonSerializerOptions.Web);
            // Un borrador nuevo con la misma huella permite renovar la firma sin cambiar el contenido.
            var row = new Motor365ParameterDraft
            {
                Id = Guid.NewGuid(), Area = Area, BaseVersion = active.ParamsVersion, ParametersJson = json,
                EngineVersion = active.EngineVersion, Hash = Hash(Area, active.EngineVersion, json),
                CreatedBy = user, CreatedAt = clock.GetUtcNow(), Reason = input.Reason.Trim(),
            };
            content.Add(row);
            return await ViewAsync(row, token);
        }, ct);

    public async Task<MotorContentVersion> ReadContentVersionAsync(string kind, int? version, CancellationToken ct)
    {
        RequireEnabled();
        _ = User;
        var fallback = MotorContentBundles.Baseline(kind);
        var rows = await content.PublishedContentAsync(kind, ct);
        var row = version.HasValue ? rows.FirstOrDefault(r => r.ContentVersion == version) : rows.FirstOrDefault();
        if (row is not null) return new(row.ContentVersion!.Value, JsonSerializer.Deserialize<JsonElement>(row.ParametersJson));
        if (version is > 1) throw new MotorException("draft_not_found");
        return new(1, fallback);
    }

    public Task<MotorDraftView> StageContentAsync(string kind, MotorStageContent input, CancellationToken ct) =>
        StageContentAsync(kind, input.ExpectedVersion, input.Reason,
            (current, _) => Task.FromResult(MotorContentBundles.Apply(kind, current.Content, input.Payload)), ct);

    internal Task<MotorDraftView> StageContentAsync(string kind, int expectedVersion, string reason,
        Func<MotorContentVersion, CancellationToken, Task<string>> build, CancellationToken ct) =>
        parameters.InTransactionAsync(true, async token =>
        {
            RequireEnabled();
            var user = User;
            var area = MotorContentBundles.Area(kind);
            var current = await ReadContentVersionAsync(kind, null, token);
            if (expectedVersion != current.Version) throw new MotorException("version_conflict");
            if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500) throw new MotorException("invalid_parameters");
            var json = await build(current, token);
            var engine = WellnessEngine.ReferenceVersion;
            var row = new Motor365ParameterDraft
            {
                Id = Guid.NewGuid(), Area = area, ContentKind = kind, BaseVersion = current.Version, ParametersJson = json,
                EngineVersion = engine, Hash = MotorContentBundles.Hash(kind, area, engine, json),
                CreatedBy = user, CreatedAt = clock.GetUtcNow(), Reason = reason.Trim(),
            };
            content.Add(row);
            return await ViewAsync(row, token);
        }, ct);

    public async Task<IReadOnlyList<MotorDraftView>> ListAsync(DateTimeOffset? before, bool hasSigningRole, CancellationToken ct)
    {
        RequireEnabled();
        var user = User;
        var rows = await content.ListAsync(before, ct);
        return await ReviewViewsAsync(rows, user, hasSigningRole, ct);
    }

    public async Task<MotorDraftView> ReadAsync(Guid id, bool hasSigningRole, CancellationToken ct)
    {
        RequireEnabled();
        var user = User;
        var row = await FindAsync(id, ct);
        return (await ReviewViewsAsync([row], user, hasSigningRole, ct))[0];
    }

    internal async Task<(Motor365ParameterDraft Draft, string Status, Motor365EngineParams? Prospective)> ReadPreviewDraftAsync(
        Guid id, WellnessGoal goal, DateTimeOffset now, CancellationToken ct)
    {
        RequireEnabled();
        var user = User;
        var row = await FindAsync(id, ct);
        if (row.ContentKind != "parameters") throw new MotorException("draft_not_found");
        if (row.PublishedVersion.HasValue || row.RevokedAt.HasValue ||
            row.EngineVersion != WellnessEngine.ReferenceVersion || !MatchesHash(row))
            throw new MotorException("draft_not_previewable");

        var pending = !row.ApprovedAt.HasValue;
        if (!pending && !await IsValidAsync(row, now, ct))
            throw new MotorException("draft_not_previewable");
        var latest = await parameters.FindParamsAsync(null, ct);
        if ((latest?.Version ?? WellnessEngine.ReferenceParametersVersion) != row.BaseVersion)
            throw new MotorException("version_conflict");

        // Definición conserva el paquete v1 cuando se publica una revisión gobernada.
        var prospective = goal == WellnessGoal.Tone
            ? await parameters.FindParamsAsync(WellnessEngine.ReferenceParametersVersion, ct)
            : new Motor365EngineParams
            {
                Version = checked(row.BaseVersion + 1), EngineVer = row.EngineVersion,
                ParametersJson = row.ParametersJson, CreatedAt = now, ChangedBy = user, Reason = row.Reason,
            };
        return (row, pending ? "pending" : "approved", prospective);
    }

    private async Task<IReadOnlyList<MotorDraftView>> ReviewViewsAsync(IReadOnlyList<Motor365ParameterDraft> rows,
        Guid user, bool hasSigningRole, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var eligibility = new Dictionary<string, bool>();
        var views = new List<MotorDraftView>(rows.Count);
        foreach (var row in rows)
        {
            var view = await ViewAsync(row, ct);
            // Capacidad para la interfaz, no un permiso persistido ni una garantía para la firma.
            if (hasSigningRole && view.Status == "pending" && !row.ReviewerId.HasValue && row.CreatedBy != user)
            {
                if (!eligibility.TryGetValue(row.Area, out var allowed))
                    eligibility[row.Area] = allowed = (await EligibleLicensesAsync(user, row.Area, now, ct)).Any();
                view = view with { MayApprove = allowed };
            }
            views.Add(view);
        }
        return views;
    }

    public Task<MotorDraftView> ApproveAsync(Guid id, MotorApproveDraft input, CancellationToken ct) =>
        parameters.InTransactionAsync(true, async token =>
        {
            RequireEnabled();
            var user = User;
            var row = await FindAsync(id, token);
            var now = clock.GetUtcNow();
            if (row.CreatedBy == user) throw new MotorException("forbidden");
            if (row.Hash != input.Hash || row.ReviewerId.HasValue) throw new MotorException("version_conflict");
            if (input.ValidUntil <= now || input.Notes?.Length > 1000) throw new MotorException("invalid_parameters");
            var licenses = await EligibleLicensesAsync(user, row.Area, now, token);
            var license = licenses.Where(l => DateOnly.FromDateTime(input.ValidUntil.UtcDateTime.AddTicks(-1)) <= l.ExpiresAt)
                .OrderByDescending(l => l.ExpiresAt).ThenBy(l => l.Id).FirstOrDefault() ?? throw new MotorException("forbidden");
            row.ReviewerId = user;
            row.LicenseId = license.Id;
            row.LicenseNumber = license.Number;
            row.ApprovedAt = now;
            row.ValidUntil = input.ValidUntil.ToUniversalTime();
            row.ApprovalNotes = input.Notes?.Trim();
            return await ViewAsync(row, token);
        }, ct);

    public Task<MotorDraftView> PublishAsync(Guid id, CancellationToken ct) =>
        parameters.InTransactionAsync(true, async token =>
        {
            RequireEnabled();
            var user = User;
            var row = await FindAsync(id, token);
            var now = clock.GetUtcNow();
            if (row.ReviewerId == user) throw new MotorException("forbidden");
            if (row.EngineVersion != WellnessEngine.ReferenceVersion ||
                !MatchesHash(row) ||
                !await IsValidAsync(row, now, token))
                throw new MotorException("content_review_required");
            if (row.ContentKind != "parameters")
            {
                if (row.ContentVersion.HasValue) return await ViewAsync(row, token);
                var latest = (await content.PublishedContentAsync(row.ContentKind, token)).FirstOrDefault()?.ContentVersion ?? 1;
                if (latest != row.BaseVersion) throw new MotorException("version_conflict");
                row.ContentVersion = checked(latest + 1);
                row.PublishedBy = user;
                row.PublishedAt = now;
                return await ViewAsync(row, token);
            }
            if (row.PublishedVersion.HasValue) return await ViewAsync(row, token);
            var active = await parameters.FindParamsAsync(null, token);
            if ((active?.Version ?? WellnessEngine.ReferenceParametersVersion) != row.BaseVersion)
                throw new MotorException("version_conflict");
            if (active is null) parameters.AddParams(MotorParameterVersions.Initial(now, user));
            var version = checked(row.BaseVersion + 1);
            parameters.AddParams(new()
            {
                Version = version, EngineVer = row.EngineVersion, ParametersJson = row.ParametersJson,
                CreatedAt = now, ChangedBy = user, Reason = row.Reason,
            });
            row.PublishedVersion = version;
            row.PublishedBy = user;
            row.PublishedAt = now;
            return await ViewAsync(row, token);
        }, ct);

    public Task<MotorDraftView> RevokeAsync(Guid id, MotorRevokeDraft input, bool canManage, CancellationToken ct) =>
        parameters.InTransactionAsync(true, async token =>
        {
            RequireEnabled();
            var user = User;
            var row = await FindAsync(id, token);
            if (!canManage && row.ReviewerId != user) throw new MotorException("forbidden");
            if (!row.ReviewerId.HasValue) throw new MotorException("content_review_required");
            if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Length > 500) throw new MotorException("invalid_parameters");
            if (row.RevokedAt is null)
            {
                row.RevokedAt = clock.GetUtcNow();
                row.RevokedBy = user;
                row.RevocationReason = input.Reason.Trim();
            }
            return await ViewAsync(row, token);
        }, ct);

    // Se llama dentro de la misma transacción que lee el plan. Nunca se recalcula con una firma vencida.
    public async Task<Motor365EngineParams?> ServingParamsAsync(WellnessGoal goal, DateTimeOffset now, CancellationToken ct)
    {
        var releases = await content.PublishedAsync(ct);
        if (releases.Count == 0) return await parameters.FindParamsAsync(null, ct);
        // Definición conserva el paquete de referencia aprobado y no hereda revisiones de nutrición.
        if (goal == WellnessGoal.Tone) return await parameters.FindParamsAsync(WellnessEngine.ReferenceParametersVersion, ct);
        foreach (var row in releases)
        {
            if (!await IsValidAsync(row, now, ct)) continue;
            var version = await parameters.FindParamsAsync(row.PublishedVersion, ct);
            if (version is not null && version.EngineVer == row.EngineVersion &&
                Hash(row.Area, version.EngineVer, version.ParametersJson) == row.Hash)
            {
                version.RequiresLiveContentReview = true;
                return version;
            }
        }
        throw ContentUnavailable();
    }

    internal static MotorException ContentUnavailable() => new("plan_locked", new(false, Unavailable, Message: new(
        "Parte de tu plan está pendiente de revisión profesional.", "Part of your plan is pending professional review.")));

    internal async Task<MotorServingCatalogs> ServingCatalogsAsync(WellnessGoal goal, DateTimeOffset now, CancellationToken ct)
    {
        if (goal == WellnessGoal.Tone) return new(null, null);
        var versions = new Dictionary<string, int>();
        var unavailable = new List<string>();
        var food = await ReadCatalogAsync<WellnessFoodCatalog>(MotorContentBundles.Food);
        var exercise = await ReadCatalogAsync<WellnessExerciseCatalog>(MotorContentBundles.Exercise);
        return new(food, exercise, versions.Count > 0 ? versions : null, unavailable.Count > 0 ? unavailable : null);

        async Task<T?> ReadCatalogAsync<T>(string kind) where T : class
        {
            var (release, governed) = await ServingContentAsync(kind, now, ct);
            if (release is not null)
            {
                versions[kind] = release.ContentVersion!.Value;
                return JsonSerializer.Deserialize<T>(release.ParametersJson, JsonSerializerOptions.Web);
            }
            if (governed) unavailable.Add(kind);
            return null;
        }
    }

    public async Task<WellnessFoodCatalog> ReadPublicFoodsAsync(CancellationToken ct)
    {
        var (row, governed) = await ServingContentAsync(MotorContentBundles.Food, clock.GetUtcNow(), ct);
        return row is not null ? JsonSerializer.Deserialize<WellnessFoodCatalog>(row.ParametersJson, JsonSerializerOptions.Web)!
            : governed ? throw ContentUnavailable() : WellnessNutrition.ReferenceCatalog();
    }

    public async Task<WellnessExerciseCatalog> ReadPublicExercisesAsync(CancellationToken ct)
    {
        var (row, governed) = await ServingContentAsync(MotorContentBundles.Exercise, clock.GetUtcNow(), ct);
        return row is not null ? JsonSerializer.Deserialize<WellnessExerciseCatalog>(row.ParametersJson, JsonSerializerOptions.Web)!
            : governed ? throw ContentUnavailable() : WellnessExercise.ReferenceCatalog();
    }

    public async Task<MotorLegalNotices> ReadLegalNoticesAsync(CancellationToken ct)
    {
        var (release, governed) = await ServingContentAsync(MotorContentBundles.Legal, clock.GetUtcNow(), ct);
        if (release is null) return new(governed ? "unavailable" : "baseline", null, null);
        return new("approved", release.ContentVersion, JsonSerializer.Deserialize<MotorContentBundles.LegalBundle>(
            release.ParametersJson, JsonSerializerOptions.Web)!.Notices);
    }

    private async Task<(Motor365ParameterDraft? Release, bool Governed)> ServingContentAsync(
        string kind, DateTimeOffset now, CancellationToken ct)
    {
        var releases = await content.PublishedContentAsync(kind, ct);
        foreach (var row in releases)
            if (row.EngineVersion == WellnessEngine.ReferenceVersion && MatchesHash(row) && await IsValidAsync(row, now, ct))
                return (row, true);
        return (null, releases.Count > 0);
    }

    private static bool MatchesHash(Motor365ParameterDraft row) => row.Hash == (row.ContentKind == "parameters"
        ? Hash(row.Area, row.EngineVersion, row.ParametersJson)
        : MotorContentBundles.Hash(row.ContentKind, row.Area, row.EngineVersion, row.ParametersJson));

    private async Task<bool> IsValidAsync(Motor365ParameterDraft row, DateTimeOffset now, CancellationToken ct) =>
        row.ReviewerId is { } signer && row.ApprovedAt <= now && row.ValidUntil > now && row.RevokedAt is null &&
        (await EligibleLicensesAsync(signer, row.Area, now, ct)).Any(l => l.Id == row.LicenseId && l.Number == row.LicenseNumber);

    private async Task<IEnumerable<MotorReviewerLicense>> EligibleLicensesAsync(Guid user, string area,
        DateTimeOffset now, CancellationToken ct)
    {
        var matrix = options.Value.Matrix.Where(r => r.Area == area && r.OrganizationId != Guid.Empty &&
            r.ProfessionalTypeId != Guid.Empty && r.StateId != Guid.Empty && !string.IsNullOrWhiteSpace(r.LicenseType)).ToArray();
        if (matrix.Length == 0) return [];
        var date = DateOnly.FromDateTime(now.UtcDateTime);
        return (await content.VerifiedLicensesAsync(user, ct)).Where(l => l.IssuedAt <= date && l.ExpiresAt >= date &&
            matrix.Any(r => r.OrganizationId == l.OrganizationId && r.ProfessionalTypeId == l.ProfessionalTypeId &&
                r.StateId == l.StateId && r.LicenseType == l.Type));
    }

    private async Task<MotorDraftView> ViewAsync(Motor365ParameterDraft row, CancellationToken ct)
    {
        var status = row.RevokedAt.HasValue ? "revoked" : row.ApprovedAt is null ? "pending" :
            await IsValidAsync(row, clock.GetUtcNow(), ct) ? "approved" : "expired";
        return new(row.Id, row.Area, row.EngineVersion, row.BaseVersion, row.Hash,
            JsonSerializer.Deserialize<JsonElement>(row.ParametersJson), row.CreatedBy, row.CreatedAt, row.Reason, status,
            row.ReviewerId is { } reviewer ? new(reviewer, row.LicenseNumber!, row.ApprovedAt!.Value, row.ValidUntil!.Value, row.ApprovalNotes) : null,
            row.PublishedVersion ?? row.ContentVersion, row.PublishedAt, row.PublishedBy,
            row.RevokedBy is { } revoker ? new(revoker, row.RevokedAt!.Value, row.RevocationReason!) : null, row.ContentKind);
    }

    private async Task<Motor365ParameterDraft> FindAsync(Guid id, CancellationToken ct) =>
        await content.FindAsync(id, ct) ?? throw new MotorException("draft_not_found");

    private void RequireEnabled()
    {
        if (!Enabled) throw new MotorException("draft_not_found");
    }

    // JSONB normaliza espacio y orden de propiedades; volver al tipo canónico preserva el hash.
    private static string Hash(string area, string engine, string json) => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(area + "\n" + engine + "\n" +
            JsonSerializer.Serialize(JsonSerializer.Deserialize<WellnessParameters>(json, JsonSerializerOptions.Web), JsonSerializerOptions.Web))));
}
