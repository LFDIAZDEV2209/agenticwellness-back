using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Exceptions;

namespace CoppAddresd.Application.Features.Motor365;

public sealed record MotorFollowUpItem(Guid Id, string Kind, string Text, string? Channel, string? Outcome, DateTimeOffset CreatedAt);
public sealed record MotorFollowUpPage(IReadOnlyList<MotorFollowUpItem> Items, int Page, bool HasNext);
public sealed record MotorFollowUpInput(string? Kind, string? Text, string? Channel, string? Outcome)
{
    public MotorFollowUpInput? Validate()
    {
        var text = Text?.Trim();
        if (Kind is not ("note" or "contact" or "adherence" or "progress") || text is not { Length: >= 1 and <= 2000 })
            return null;
        if (Kind == "contact" ? Channel is not ("phone" or "message" or "in-person") || Outcome is not ("reached" or "no-answer")
            : Channel is not null || Outcome is not null)
            return null;
        return this with { Text = text };
    }
}
public sealed record MotorFollowUpSaved(MotorFollowUpItem? Item, bool Created);

public interface IMotorFollowUpStore
{
    Task<MotorFollowUpPage> ReadAsync(Guid patientId, int page, CancellationToken ct);
    Task<MotorFollowUpItem?> GetAsync(Guid patientId, Guid id, CancellationToken ct);
    Task<MotorFollowUpSaved> CreateAsync(Guid patientId, Guid actorId, Guid requestId, MotorFollowUpInput input, CancellationToken ct);
}

public sealed class MotorFollowUpAccess(IPatientScopeActor actor, IPatientScopeStore scope)
{
    public const string View = "Program.FollowUpView";
    public const string Manage = "Program.FollowUpManage";
    public const string ExerciseView = "Program.ExerciseSessionView";
    public const string ExerciseManage = "Program.ExerciseSessionManage";

    public Task<Guid> EnsureAssignedAsync(Guid patientId, bool writing, CancellationToken ct) =>
        EnsureAsync(patientId, View, writing ? Manage : null, ct);

    public Task<Guid> EnsureExerciseSessionAsync(Guid patientId, bool writing, CancellationToken ct) =>
        EnsureAsync(patientId, ExerciseView, writing ? ExerciseManage : null, ct);

    private async Task<Guid> EnsureAsync(Guid patientId, string read, string? write, CancellationToken ct)
    {
        if (actor.UserId is not { } actorId ||
            !await actor.HasPermissionAsync("Program.Profile360View", ct) ||
            !await actor.HasPermissionAsync(read, ct) ||
            (write is not null && !await actor.HasPermissionAsync(write, ct)))
            throw new ForbiddenException("No tienes acceso a este registro del equipo.");

        // No usar la excepción global de Admin que aplica a otros datos del Perfil 360.
        var professional = await actor.ProfessionalIdAsync(ct);
        if (professional is null || !await scope.ContainsAsync(scope.VisiblePatients(professional, false), patientId, ct))
            throw new NotFoundException("Recurso no encontrado.");
        return actorId;
    }
}
