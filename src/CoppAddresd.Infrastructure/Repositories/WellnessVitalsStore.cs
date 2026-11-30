using CoppAddresd.Application.Features.Measurements.Wellness;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed class WellnessVitalsStore(AppDbContext db) : IWellnessVitalsStore
{
    public async Task<bool> PutAsync(Guid patientId, VitalCapture capture, CancellationToken ct)
    {
        var observed = capture.ObservedAt.UtcDateTime;
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO app.wellness_vital_readings
              (patient_id, id, metric, value, diastolic, source, observed_at, device, note)
            VALUES ({patientId}, {capture.Id}, {capture.Metric}, {capture.Value}, {capture.Diastolic},
              {capture.Source}, {observed}, {capture.Device}, {capture.Note})
            ON CONFLICT (patient_id, id) DO NOTHING
            """, ct);
        if (inserted == 1) return true;
        // La repetición exacta no añade revisiones; una llave reutilizada con otros datos sí es conflicto.
        return await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
              SELECT 1 FROM app.wellness_vital_readings
              WHERE patient_id = {patientId} AND id = {capture.Id} AND metric = {capture.Metric}
                AND value = {capture.Value} AND diastolic IS NOT DISTINCT FROM {capture.Diastolic}
                AND source = {capture.Source} AND observed_at = {observed}
                AND device IS NOT DISTINCT FROM {capture.Device} AND note IS NOT DISTINCT FROM {capture.Note}
            ) AS "Value"
            """).SingleAsync(ct);
    }

    public async Task<IReadOnlyList<VitalRow>> ReadAsync(Guid patientId, DateTime from, DateTime to, CancellationToken ct) =>
        await db.Database.SqlQuery<VitalRow>($"""
            SELECT id "Id", metric "Metric", value "Value", diastolic "Diastolic", source "Source",
              source_channel "SourceChannel", observed_at "ObservedAt", device "Device", note "Note"
            FROM app.read_wellness_vitals({patientId}, {from}, {to})
            ORDER BY observed_at DESC, recorded_at DESC, id DESC
            """).ToListAsync(ct);
}
