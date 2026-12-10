using CoppAddresd.Application.Features.Wellness365;
using CoppAddresd.Domain.Exceptions;

namespace CoppAddresd.Application.Features.Motor365;

public sealed record MotorDayCheckin(int Day, bool Pending);

public interface IMotorDayCheckinReader
{
    Task<MotorDayCheckin?> ReadAsync(Guid patientId, Guid userId, DateTimeOffset now, CancellationToken ct);
}

/// <summary>Consulta el Motor 365 autorizado sin persistir el ancla del calendario.</summary>
public sealed class MotorDayCheckinReader(IMotor365Store store, IWellnessPlanGate gate) : IMotorDayCheckinReader
{
    public Task<MotorDayCheckin?> ReadAsync(Guid patientId, Guid userId, DateTimeOffset now, CancellationToken ct) =>
        store.InTransactionAsync<MotorDayCheckin?>(write: false, async token =>
        {
            var subject = await store.FindSubjectAsync(patientId, token);
            if (subject?.Id != patientId || subject.UserId != userId)
                throw new ForbiddenException("VITA_PATIENT_UNAVAILABLE");
            var data = await store.LoadAsync(patientId, tracked: false, token);
            if (data.Person is null) return null;
            if (await gate.CheckAsync(patientId, token) is not null) return new(0, false);
            return MotorPeople.ProjectDayCheckin(subject, data with { BirthDate = subject.BirthDate }, now);
        }, ct);
}
