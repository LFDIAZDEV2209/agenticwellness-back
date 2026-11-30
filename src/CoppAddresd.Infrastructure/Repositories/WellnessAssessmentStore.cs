using System.Data;
using CoppAddresd.Application.Features.WellnessAssessments;
using CoppAddresd.Domain.Entities.WellnessAssessments;
using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Infrastructure.Repositories;

public sealed class WellnessAssessmentStore(AppDbContext db) : IWellnessAssessmentStore
{
    public Task<AssessmentSnapshot?> ReadAsync(Guid patientId, int? version, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync<AssessmentSnapshot?>(async token =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            var versionNumber = await db.Set<AssessmentCatalog>()
                .Where(catalog => version == null || catalog.Version == version)
                .MaxAsync(catalog => (int?)catalog.Version, token);
            if (versionNumber is not { } active) return null;

            var batteries = await db.Set<AssessmentBattery>().AsNoTracking().Where(row => row.Version == active)
                .OrderBy(row => row.Position).ToListAsync(token);
            var questions = await db.Set<AssessmentQuestion>().AsNoTracking().Where(row => row.Version == active)
                .OrderBy(row => row.Position).ToListAsync(token);
            var answers = db.Set<AssessmentAnswer>().AsNoTracking()
                .Where(row => row.PatientId == patientId && row.Version == active);
            var current = await answers.Where(row => !answers.Any(newer => newer.QuestionId == row.QuestionId &&
                    newer.Revision > row.Revision))
                .ToDictionaryAsync(row => row.QuestionId, token);
            var paused = await db.Set<AssessmentPause>().AsNoTracking()
                .AnyAsync(row => row.PatientId == patientId && row.Version == active && row.IsPaused, token);

            var submission = await db.Motor365Screenings.AsNoTracking().Where(row => row.PersonId == patientId)
                .OrderByDescending(row => row.RecordedAt).ThenByDescending(row => row.SubmissionId)
                .Select(row => new { row.SubmissionId, row.RecordedAt, row.ParQ2, row.ParQ5, row.Nqs1 })
                .FirstOrDefaultAsync(token);

            var screening = new Dictionary<string, AssessmentScreeningAnswer>(StringComparer.Ordinal);
            if (submission is not null)
            {
                Add("parq-chest-activity", submission.ParQ2);
                Add("parq-bones", submission.ParQ5);
                Add("nqs-pregnancy", submission.Nqs1);

                void Add(string key, short? value)
                {
                    if (value is 0 or 1)
                        screening.Add(key, new(value == 1 ? "yes" : "no", submission.SubmissionId, submission.RecordedAt));
                }
            }

            await transaction.CommitAsync(token);
            return new(active, paused, batteries, questions, current, screening);
        }, ct);

    public Task<AssessmentQuestion?> ReadQuestionAsync(int version, string questionId, CancellationToken ct) =>
        db.Set<AssessmentQuestion>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Version == version && row.Id == questionId, ct);

    public async Task<bool> SaveAnswerAsync(AssessmentAnswer answer, CancellationToken ct)
    {
        // La revisión única arbitra correcciones simultáneas y la operación única permite reintentos tardíos.
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO wellness_assessment.answers
                (patient_id, operation_id, version, question_id, revision, value, channel, answered_at)
            SELECT {answer.PatientId}, {answer.OperationId}, {answer.Version}, {answer.QuestionId},
                   {answer.Revision}, {answer.Value}, {answer.Channel}, {answer.AnsweredAt}
            WHERE {answer.Revision} = 1 + COALESCE((
                SELECT MAX(revision) FROM wellness_assessment.answers
                WHERE patient_id = {answer.PatientId} AND version = {answer.Version} AND question_id = {answer.QuestionId}
            ), 0)
            ON CONFLICT DO NOTHING
            """, ct);
        if (inserted == 1) return true;

        return await db.Set<AssessmentAnswer>().AsNoTracking().AnyAsync(row =>
            row.PatientId == answer.PatientId && row.OperationId == answer.OperationId && row.Version == answer.Version &&
            row.QuestionId == answer.QuestionId && row.Revision == answer.Revision &&
            row.Value == answer.Value && row.Channel == answer.Channel, ct);
    }

    public async Task<bool> SetPauseAsync(Guid patientId, AssessmentPauseInput input, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO wellness_assessment.pauses (patient_id, version, is_paused)
            SELECT {patientId}, version, {input.Paused}
            FROM wellness_assessment.catalogs WHERE version = {input.Version}
            ON CONFLICT (patient_id, version) DO UPDATE SET is_paused = EXCLUDED.is_paused
            """, ct) == 1;
}
