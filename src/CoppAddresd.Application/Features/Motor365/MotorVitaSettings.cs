using CoppAddresd.Application.Features.Wellness365;
using CoppAddresd.Domain.Wellness365;

namespace CoppAddresd.Application.Features.Motor365;

/// <summary>Códigos del plan autorizado, sin medidas ni datos de la evaluación.</summary>
public sealed record MotorVitaSettings(string Goal, string PaceToday, string PaceNext);

public sealed partial class MotorPeople
{
    internal Task<MotorVitaSettings?> VitaSettingsAsync(Guid patientId, Guid userId,
        IWellnessPlanGate gate, CancellationToken ct) =>
        store.InTransactionAsync<MotorVitaSettings?>(write: false, async token =>
        {
            var subject = await store.FindSubjectAsync(patientId, token);
            if (userId == Guid.Empty || subject?.Id != patientId || subject.UserId != userId)
                throw new MotorException("forbidden");
            var data = (await store.LoadAsync(patientId, tracked: false, token)) with { BirthDate = subject.BirthDate };
            if (data.Person is not { } person) return null;
            if (await gate.CheckAsync(patientId, token) is not null) throw new MotorException("plan_locked");
            var now = clock.GetUtcNow();
            SyncCalendar(subject, person, now);
            var dto = ToPerson(subject, person, data, LocalDate(subject, now));
            RequirePlan(dto.Status);
            var profile = WithPaceHistory(Profile(person, dto.Day, data.BirthDate), person, data.PaceChanges);
            var next = Math.Min(dto.Day + 1, WellnessEngine.PlanLength);
            return new(dto.Goal, Pace(profile.PaceOn(dto.Day)), Pace(profile.PaceOn(next)));
        }, ct);
}
