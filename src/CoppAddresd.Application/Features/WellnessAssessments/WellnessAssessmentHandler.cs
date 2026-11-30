using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities.WellnessAssessments;
using CoppAddresd.Domain.Exceptions;
using FluentValidation;
using MediatR;

namespace CoppAddresd.Application.Features.WellnessAssessments;

public sealed class WellnessAssessmentHandler(IPatientScopeGuard scope, IWellnessAssessmentStore store, TimeProvider clock) :
    IRequestHandler<GetAssessmentNext, AssessmentNext>,
    IRequestHandler<GetAssessmentProgress, AssessmentProgress>,
    IRequestHandler<GetAssessmentResults, AssessmentResults>,
    IRequestHandler<PutAssessmentAnswer, int?>,
    IRequestHandler<PutAssessmentPause, bool>
{
    public async Task<AssessmentNext> Handle(GetAssessmentNext request, CancellationToken ct)
    {
        EnsureLanguage(request.Language);
        if (request.Limit is < 1 or > 3) throw new ValidationException("El límite debe estar entre 1 y 3.");
        var view = BuildResults(await ReadAsync(request.UserId, null, ct), request.Language);
        if (view.Progress.Paused) return new(view.Progress, null, []);

        foreach (var battery in view.Batteries)
        {
            var prompts = battery.Questions.Where(question => question.Status == "pending")
                .Take(request.Limit).Select(question => question.Question).ToArray();
            if (prompts.Length > 0) return new(view.Progress, battery.Id, prompts);
        }

        return new(view.Progress, null, []);
    }

    public async Task<AssessmentProgress> Handle(GetAssessmentProgress request, CancellationToken ct) =>
        BuildResults(await ReadAsync(request.UserId, null, ct), "es").Progress;

    public async Task<AssessmentResults> Handle(GetAssessmentResults request, CancellationToken ct)
    {
        EnsureLanguage(request.Language);
        return BuildResults(await ReadAsync(request.UserId, request.Version, ct), request.Language);
    }

    public async Task<int?> Handle(PutAssessmentAnswer request, CancellationToken ct)
    {
        var input = request.Input;
        var value = input.Value?.Trim();
        if (input.Version < 1 || input.OperationId == Guid.Empty || input.ExpectedRevision is < 0 or int.MaxValue ||
            value is null or { Length: 0 or > 500 } || value.Contains('\0') || input.Channel is not ("manual" or "ia"))
            throw new ValidationException("La respuesta, revisión, canal o identificador de operación son inválidos.");

        var patientId = await scope.EnsureSelfAsync(request.UserId, ct);
        var question = await store.ReadQuestionAsync(input.Version, request.QuestionId, ct)
            ?? throw new NotFoundException("La pregunta no existe en la versión indicada.");
        if (question.ScreeningKey is not null) return null;
        if (question.Kind == "yes_no" && value is not ("yes" or "no"))
            throw new ValidationException("La respuesta debe ser yes o no.");

        var answer = new AssessmentAnswer
        {
            PatientId = patientId, OperationId = input.OperationId, Version = input.Version,
            QuestionId = question.Id, Value = value, Channel = input.Channel,
            Revision = input.ExpectedRevision + 1, AnsweredAt = clock.GetUtcNow()
        };
        return await store.SaveAnswerAsync(answer, ct) ? answer.Revision : null;
    }

    public async Task<bool> Handle(PutAssessmentPause request, CancellationToken ct)
    {
        var patientId = await scope.EnsureSelfAsync(request.UserId, ct);
        return await store.SetPauseAsync(patientId, request.Input, ct);
    }

    private async Task<AssessmentSnapshot> ReadAsync(Guid userId, int? version, CancellationToken ct)
    {
        var patientId = await scope.EnsureSelfAsync(userId, ct);
        return await store.ReadAsync(patientId, version, ct)
            ?? throw new NotFoundException("La versión del catálogo no existe.");
    }

    private static void EnsureLanguage(string language)
    {
        if (language is not ("es" or "en")) throw new ValidationException("El idioma debe ser es o en.");
    }

    private static AssessmentResults BuildResults(AssessmentSnapshot snapshot, string language)
    {
        var questions = snapshot.Questions.ToLookup(question => question.BatteryId);
        var batteries = snapshot.Batteries.Select(battery =>
        {
            var results = questions[battery.Id].Select(question => BuildQuestion(snapshot, question, language)).ToArray();
            return new AssessmentBatteryResult(battery.Id, language == "en" ? battery.TitleEn : battery.TitleEs,
                results.Length > 0 && results.All(question => question.Status == "answered"), results);
        }).ToArray();
        var completed = batteries.Count(battery => battery.Completed);
        return new(new(snapshot.Version, completed, batteries.Length, snapshot.Paused, completed < batteries.Length), batteries);
    }

    private static AssessmentQuestionResult BuildQuestion(AssessmentSnapshot snapshot, AssessmentQuestion question, string language)
    {
        var prompt = new AssessmentPrompt(question.Id, language == "en" ? question.TextEn : question.TextEs, question.Kind);
        if (question.ScreeningKey is { } key)
        {
            var source = snapshot.Screening.GetValueOrDefault(key);
            var reference = new AssessmentScreeningSource(key.StartsWith("parq-", StringComparison.Ordinal) ? "parq" : "nqs",
                key, source?.SubmissionId);
            return new(prompt, source is null ? "pending_screening" : "answered", source?.Value, null, null, source?.RecordedAt, reference);
        }

        return snapshot.Answers.TryGetValue(question.Id, out var answer)
            ? new(prompt, "answered", answer.Value, answer.Channel, answer.Revision, answer.AnsweredAt, null)
            : new(prompt, "pending", null, null, null, null, null);
    }
}
