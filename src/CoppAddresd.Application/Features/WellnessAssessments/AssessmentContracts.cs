using CoppAddresd.Domain.Entities.WellnessAssessments;
using MediatR;

namespace CoppAddresd.Application.Features.WellnessAssessments;

public sealed record GetAssessmentNext(Guid UserId, string Language, int Limit) : IRequest<AssessmentNext>;
public sealed record GetAssessmentProgress(Guid UserId) : IRequest<AssessmentProgress>;
public sealed record GetAssessmentResults(Guid UserId, string Language, int? Version) : IRequest<AssessmentResults>;
public sealed record PutAssessmentAnswer(Guid UserId, string QuestionId, AssessmentAnswerInput Input) : IRequest<int?>;
public sealed record PutAssessmentPause(Guid UserId, AssessmentPauseInput Input) : IRequest<bool>;

public sealed record AssessmentAnswerInput(int Version, Guid OperationId, int ExpectedRevision, string? Value, string? Channel);
public sealed record AssessmentPauseInput(int Version, bool Paused);
public sealed record AssessmentProgress(int Version, int CompletedBatteries, int TotalBatteries, bool Paused, bool ShowHomeCard);
public sealed record AssessmentNext(AssessmentProgress Progress, string? BatteryId, IReadOnlyList<AssessmentPrompt> Questions);
public sealed record AssessmentResults(AssessmentProgress Progress, IReadOnlyList<AssessmentBatteryResult> Batteries);
public sealed record AssessmentBatteryResult(string Id, string Title, bool Completed, IReadOnlyList<AssessmentQuestionResult> Questions);
public sealed record AssessmentPrompt(string Id, string Text, string Kind);
public sealed record AssessmentQuestionResult(AssessmentPrompt Question, string Status, string? Value, string? Channel,
    int? Revision, DateTimeOffset? AnsweredAt, AssessmentScreeningSource? Source);
public sealed record AssessmentScreeningSource(string Instrument, string QuestionId, Guid? SubmissionId);
public sealed record AssessmentScreeningAnswer(string Value, Guid SubmissionId, DateTimeOffset RecordedAt);

public sealed record AssessmentSnapshot(int Version, bool Paused, IReadOnlyList<AssessmentBattery> Batteries,
    IReadOnlyList<AssessmentQuestion> Questions, IReadOnlyDictionary<string, AssessmentAnswer> Answers,
    IReadOnlyDictionary<string, AssessmentScreeningAnswer> Screening);

public interface IWellnessAssessmentStore
{
    Task<AssessmentSnapshot?> ReadAsync(Guid patientId, int? version, CancellationToken ct);
    Task<AssessmentQuestion?> ReadQuestionAsync(int version, string questionId, CancellationToken ct);
    Task<bool> SaveAnswerAsync(AssessmentAnswer answer, CancellationToken ct);
    Task<bool> SetPauseAsync(Guid patientId, AssessmentPauseInput input, CancellationToken ct);
}
