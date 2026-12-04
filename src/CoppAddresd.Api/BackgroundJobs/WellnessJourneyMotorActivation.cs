using System.Text.Json;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Infrastructure.Services;

namespace CoppAddresd.Api.BackgroundJobs;

public sealed class WellnessJourneyMotorActivation(WellnessJourneyStore store, MotorPeople people)
{
    public async Task<bool> ProvisionAsync(WellnessJourneyClaim claim, CancellationToken ct)
    {
        var enrollment = await store.ReadEnrollmentAsync(claim, ct);
        if (enrollment is null) return false; // El lease expiró o ya lo procesó otro worker.

        var access = enrollment.OwnerId is { } owner ? await store.GetAccessAsync(owner, ct) : null;
        if (access is not { MembershipActive: true, ConsentCurrent: true }
            || access.PatientId != enrollment.PatientId || access.PaymentId != enrollment.PaymentId)
            throw new MotorException("journey_access_changed");

        var draft = JsonSerializer.Deserialize<WellnessJourneyDemoController.JourneyDraft>(
            enrollment.DraftJson, JsonSerializerOptions.Web);
        if (draft is null || WellnessJourneyDemoController.Validate(draft) is not null)
            throw new MotorException("invalid_submission");

        // El aviso del cuestionario no es el recibo legal. Motor 365 busca y
        // enlaza los recibos vigentes del dueño, sin aceptar nada en su nombre.
        var input = new MotorPersonInput(null, enrollment.SubmissionId, null, draft.Sex, draft.Age,
            Round(draft.HeightCm), Round(draft.WeightKg), Round(draft.WaistCm), Round(draft.TargetWeightKg),
            draft.Activity, draft.Goal, draft.Pace, draft.Vegetarian ? 1 : 0, draft.DairyFree ? 1 : 0,
            Answers(draft.Parq!), Answers(draft.Nqs!), draft.DoctorConfirmed, draft.NutritionistConfirmed,
            new(null, null), null, null, null);
        var validation = await new MotorPersonInputValidator().ValidateAsync(input, ct);
        if (!validation.IsValid) throw new MotorException("invalid_submission");

        // El alta conserva la revisión profesional cuando el formulario presenta alertas.
        await people.ProvisionFromJourneyAsync(enrollment.PatientId, enrollment.OwnerId!.Value, input, ct);
        return true;
    }

    private static decimal? Round(decimal? value) =>
        value is { } number ? decimal.Round(number, 2, MidpointRounding.AwayFromZero) : null;

    private static short?[] Answers(int?[] answers) => answers.Select(answer => (short?)answer).ToArray();
}
