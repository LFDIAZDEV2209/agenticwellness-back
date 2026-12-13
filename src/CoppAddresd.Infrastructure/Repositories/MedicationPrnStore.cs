using CoppAddresd.Application.Features.Medications;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed partial class MedicationControlStore
{
    private IQueryable<MedicationPrnRegimen> PrnRows(Guid patient)
        => db.Set<MedicationPrnRegimen>().AsNoTracking().Where(r => r.PatientId == patient);

    private static PrnDto PrnView(MedicationPrnRegimen r) => new(r.Id, r.Name, r.Dosage, r.Unit,
        r.MinIntervalMinutes, r.MaxPerDay, r.TimeZone, r.StartDate, r.EndDate, r.Reason);

    public async Task<IReadOnlyList<PrnDto>> ListPrnAsync(Guid patientId, CancellationToken ct)
    {
        var rows = await PrnRows(patientId).OrderBy(r => r.Name).ToListAsync(ct);
        var now = Now;
        return rows.Where(r => PrnRules.Active(r, now)).Select(PrnView).ToArray();
    }

    public Task<PrnDto> CreatePrnAsync(Guid patientId, Guid actor, CreatePrnRequest input, CancellationToken ct)
        => InPatientTransactionAsync(patientId, async () =>
        {
            PrnRules.Validate(input);
            if (!(await GetAccessAsync(patientId, ct)).Enabled || !await IsActivePatientAsync(patientId, ct))
                throw new ForbiddenException("La pauta no está disponible para esta cuenta.");
            var prior = await MonitoringReplayAsync(patientId, actor, "prn_create", input.ClientRequestId, input, ct);
            if (prior.HasValue) return PrnView(await PrnRows(patientId).SingleAsync(r => r.Id == prior, ct));
            var name = input.Name.Trim();
            var rows = await PrnRows(patientId).Where(r => (!r.EndDate.HasValue || r.EndDate >= input.StartDate)
                && (input.EndDate == null || r.StartDate <= input.EndDate)).ToListAsync(ct);
            if (rows.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw Conflict("Ya existe una pauta a demanda de este medicamento para esas fechas.");
            var regimen = new MedicationPrnRegimen
            {
                Id = Guid.NewGuid(), PatientId = patientId, Name = name, Dosage = input.Dosage, Unit = input.Unit.Trim(),
                MinIntervalMinutes = input.MinIntervalMinutes, MaxPerDay = input.MaxPerDay, TimeZone = input.TimeZone,
                StartDate = input.StartDate, EndDate = input.EndDate, Reason = input.Reason, CreatedBy = actor, CreatedAt = Now
            };
            db.Add(regimen);
            AddMonitoringOperation(patientId, actor, "prn_create", input.ClientRequestId, input, regimen.Id);
            AddMedicationAudit(patientId, actor, "staff_recorded", "prn_created", "prn_regimen", regimen.Id);
            await db.SaveChangesAsync(ct);
            return PrnView(regimen);
        }, ct);

    private IQueryable<PrnIntakeDto> PrnEvents(Guid patientId, Guid? eventId = null)
        => from e in db.Set<MedicationPrnIntake>().AsNoTracking()
           join r in PrnRows(patientId) on e.RegimenId equals r.Id
           where e.PatientId == patientId && (eventId == null || e.Id == eventId)
           orderby e.OccurredAt descending, e.Id descending
           select new PrnIntakeDto(e.Id, r.Id, r.Name, r.Dosage, r.Unit, e.OccurredAt, e.Reason);

    public async Task<IReadOnlyList<PrnIntakeDto>> PrnHistoryAsync(Guid patientId, CancellationToken ct)
        => await PrnEvents(patientId).Take(100).ToListAsync(ct);

    public async Task ValidatePrnAsync(Guid patientId, Guid regimenId, DateTime taken, CancellationToken ct)
        => await CheckPrnAsync(patientId, regimenId, taken, ct);

    private async Task<MedicationPrnRegimen> CheckPrnAsync(Guid patientId, Guid regimenId, DateTime taken, CancellationToken ct)
    {
        var regimen = await PrnRows(patientId).SingleOrDefaultAsync(r => r.Id == regimenId, ct) ?? throw Missing();
        var events = db.Set<MedicationPrnIntake>().AsNoTracking()
            .Where(x => x.PatientId == patientId && x.RegimenId == regimenId);
        var date = PrnRules.LocalDay(regimen, taken);
        var previous = await events.Where(x => x.OccurredAt <= taken).MaxAsync(x => (DateTime?)x.OccurredAt, ct);
        var next = await events.Where(x => x.OccurredAt > taken).MinAsync(x => (DateTime?)x.OccurredAt, ct);
        var count = await events.CountAsync(x => x.LocalDate == date, ct);
        PrnRules.Check(regimen, taken, Now, previous, next, count);
        return regimen;
    }

    public Task<PrnIntakeDto> RecordPrnAsync(Guid patientId, Guid actor, Guid regimenId,
        RecordPrnRequest input, CancellationToken ct)
        => InPatientTransactionAsync(patientId, () => RecordPrnInTransactionAsync(patientId, actor, regimenId, input, "app", ct), ct);

    internal async Task<PrnIntakeDto> RecordPrnInTransactionAsync(Guid patientId, Guid actor, Guid regimenId,
        RecordPrnRequest input, string channel, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Se requiere la transacción del paciente.");
        PrnRules.ValidateOperation(input.ClientRequestId, input.Reason);
        if (!(await GetAccessAsync(patientId, ct)).Enabled || !await IsActivePatientAsync(patientId, ct)
            || !await db.PatientProfiles.AnyAsync(p => p.Id == patientId && p.UserId == actor, ct))
            throw new ForbiddenException("La toma no está disponible para esta cuenta.");
        var body = new { regimenId, input, channel };
        var prior = await MonitoringReplayAsync(patientId, actor, "prn_intake", input.ClientRequestId, body, ct);
        if (prior.HasValue) return await PrnEvents(patientId, prior).SingleAsync(ct);
        var taken = input.OccurredAt.UtcDateTime;
        var regimen = await CheckPrnAsync(patientId, regimenId, taken, ct);
        var entry = new MedicationPrnIntake
        {
            Id = Guid.NewGuid(), PatientId = patientId, RegimenId = regimenId, OccurredAt = taken,
            LocalDate = PrnRules.LocalDay(regimen, taken), ActorId = actor, RecordedAt = Now, Channel = channel, Reason = input.Reason
        };
        db.Add(entry);
        AddMonitoringOperation(patientId, actor, "prn_intake", input.ClientRequestId, body, entry.Id);
        AddMedicationAudit(patientId, actor, "patient_reported", "prn_recorded", "prn_intake", entry.Id);
        await db.SaveChangesAsync(ct);
        return new(entry.Id, regimen.Id, regimen.Name, regimen.Dosage, regimen.Unit, taken, entry.Reason);
    }
}
