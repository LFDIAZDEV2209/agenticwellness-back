using System.Data.Common;
using System.Buffers.Binary;
using System.Text.Json;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Application.Features.Wellness365;
using CoppAddresd.Domain.Wellness365;
using MediatR;

namespace CoppAddresd.Application.Features.Motor365;

public sealed record WriteMotorPerson(Guid? Id, MotorPersonInput Input) : IRequest<MotorPersonWrite>;
public sealed record UpdateMotorPerson(Guid Id, MotorPersonInput Input) : IRequest<MotorPersonResult>;
public sealed record GetMotorPerson(Guid Id) : IRequest<MotorPersonDto>;
public sealed record GetMotorPlan(Guid Id) : IRequest<MotorPlanDto>;
public sealed record GetMotorDay(Guid Id, int Day) : IRequest<MotorDayDto>;
public sealed record GetMotorEvents(Guid Id) : IRequest<IReadOnlyList<MotorEventDto>>;
public sealed record PutMotorLog(Guid Id, int Day, MotorLogInput Input, bool CreateIfAbsent = false) : IRequest<MotorLogResult>;

public sealed class WriteMotorPersonHandler(MotorPeople people) : IRequestHandler<WriteMotorPerson, MotorPersonWrite>
{
    public Task<MotorPersonWrite> Handle(WriteMotorPerson request, CancellationToken ct) => people.WriteAsync(request, ct);
}

public sealed class UpdateMotorPersonHandler(MotorPeople people) : IRequestHandler<UpdateMotorPerson, MotorPersonResult>
{
    public async Task<MotorPersonResult> Handle(UpdateMotorPerson request, CancellationToken ct) =>
        (await people.WriteAsync(new(request.Id, request.Input), ct)).Result;
}

public sealed class GetMotorPersonHandler(MotorPeople people) : IRequestHandler<GetMotorPerson, MotorPersonDto>
{
    public Task<MotorPersonDto> Handle(GetMotorPerson request, CancellationToken ct) => people.ReadAsync(request.Id, ct);
}

public sealed class GetMotorPlanHandler(MotorPeople people) : IRequestHandler<GetMotorPlan, MotorPlanDto>
{
    public Task<MotorPlanDto> Handle(GetMotorPlan request, CancellationToken ct) =>
        people.ReadPlanAsync(request.Id, ct);
}

public sealed class GetMotorDayHandler(MotorPeople people) : IRequestHandler<GetMotorDay, MotorDayDto>
{
    public Task<MotorDayDto> Handle(GetMotorDay request, CancellationToken ct) =>
        people.CalculateAsync(request.Id, (_, calculation) =>
        {
            MotorPeople.RequireCompleteCatalogs(calculation.Catalogs);
            return MotorProjection.WithMenu(calculation.Profile, calculation.Result.Days[request.Day - 1], calculation.Version);
        }, ct, request.Day,
            includeProjections: false, operation: "day");
}

public sealed class GetMotorEventsHandler(MotorPeople people) : IRequestHandler<GetMotorEvents, IReadOnlyList<MotorEventDto>>
{
    public Task<IReadOnlyList<MotorEventDto>> Handle(GetMotorEvents request, CancellationToken ct) =>
        people.ReadEventsAsync(request.Id, ct);
}

public sealed class PutMotorLogHandler(MotorPeople people) : IRequestHandler<PutMotorLog, MotorLogResult>
{
    public Task<MotorLogResult> Handle(PutMotorLog request, CancellationToken ct) => people.CloseDayAsync(request, ct);
}

internal sealed record MotorView(MotorPersonDto Person, int Day, IReadOnlyList<Motor365DailyLog> Logs,
    IReadOnlyList<Motor365EngineEvent>? WeeklyHistory = null)
{
    // Historial completo de ritmos; los límites de Acelerar cuentan todo lo guardado.
    public IReadOnlyList<Motor365PaceChange> PaceChanges { get; init; } = [];
}
internal sealed record MotorCalculation(WellnessProfile Profile, WellnessSimulation Result, int Version,
    bool RequiresLiveContentReview, MotorServingCatalogs? Catalogs);

/// <summary>Orquesta el perfil propio o asignado y el cálculo versionado del motor.</summary>
public sealed partial class MotorPeople(IMotor365Store store, IMotor365Actor actor, IPatientScopeGuard scope, TimeProvider clock,
    IMotor365SnapshotQueue? snapshots = null, Motor365Telemetry? telemetry = null, IProtocolRewards? protocolRewards = null,
    Motor365ContentPublication? publication = null,
    CoppAddresd.Application.Features.VitaProactive.IVitaProactiveEventQueue? proactiveQueue = null,
    Microsoft.Extensions.Logging.ILogger<MotorPeople>? logger = null)
{
    private const int EnergyCalculationRevision = 2;
    private const int NutritionCalculationRevision = 2;

    public Task<MotorPersonWrite> WriteAsync(WriteMotorPerson request, CancellationToken ct) =>
        WriteAsync(request, null, ct);

    // Entrada interna del worker: el dueño se obtiene del recorrido guardado,
    // no de un ID que haya enviado la app ni de un contexto HTTP del worker.
    public Task<MotorPersonWrite> ProvisionFromJourneyAsync(Guid patientId, Guid userId, MotorPersonInput input,
        CancellationToken ct) =>
        WriteAsync(new(null, input), (patientId, userId), ct);

    private async Task<MotorPersonWrite> WriteAsync(WriteMotorPerson request, (Guid Patient, Guid Owner)? journey,
        CancellationToken ct)
    {
        int? adjustments = null;
        var result = await store.InTransactionAsync<MotorPersonWrite>(true, async token =>
        {
            var input = request.Input;
            var subject = journey is { } enrollment
                ? await store.FindSubjectAsync(enrollment.Patient, token)
                : await SubjectAsync(request.Id ?? input.Id, write: true, token);
            if (subject is null || (journey.HasValue && subject.UserId != journey.Value.Owner))
                throw new MotorException("person_not_found");
            var data = (await store.LoadAsync(subject.Id, tracked: true, token)) with { BirthDate = subject.BirthDate };
            var now = clock.GetUtcNow();
            var local = LocalDate(subject, now);
            if (journey.HasValue && data.Person is { } existing)
                return new(new(subject.Id, Status(existing, data, Day(existing, local)),
                    data.Screening?.SubmissionId, existing.PlanVersion), false);
            var created = data.Person is null;
            if (created && request.Id.HasValue) throw new MotorException("person_not_found");
            var person = data.Person ?? new Motor365Person { PatientId = subject.Id, StartDate = local };
            SyncCalendar(subject, person, now);
            var previous = created ? null : ToPerson(subject, person, data, local);
            var priorProfile = publication is not null && previous?.Status.Ok == true
                ? RecordedProfile(person, data, previous.Day) : null;
            var receipt = data.Receipts;
            if (input.Terms is not null && subject.UserId is { } owner)
            {
                receipt = await store.FindCurrentReceiptsAsync(subject.Id, owner, linked: false, input.Terms.Version, token);
                if (receipt is null) throw Gate("terms");
            }

            ApplyProfile(person, input);
            if (subject.BirthDate is { } birth && birth.Year <= person.StartDate.Year) person.BirthYear = birth.Year;
            if (person.BirthYear < 1900)
                throw new MotorException("invalid_request", issues: [new("invalid_field", "age")]);
            var profileChanged = previous is not null && ProfileChanged(person, previous, data.BirthDate);
            var screening = data.Screening;
            var parq = input.ParqA ?? ReadParq(screening) ?? new short?[7];
            var nqs = input.NqA ?? ReadNqs(screening) ?? new short?[6];
            var answersChanged = screening is null || !parq.SequenceEqual(ReadParq(screening)!) || !nqs.SequenceEqual(ReadNqs(screening)!);
            var newSubmission = input.SubmissionId is { } submission && submission != screening?.SubmissionId;
            var replacesScreening = (answersChanged && (input.ParqA is not null || input.NqA is not null || newSubmission))
                || newSubmission || (profileChanged && screening is not null);
            var logbook = data.Logs.ToDictionary(log => log.Day);
            var day = Day(person, local);
            int? firstChangedDay = null;
            foreach (var (number, log) in input.Log ?? [])
            {
                if (ApplyLog(person, day, logbook, number, log))
                    firstChangedDay = Math.Min(firstChangedDay ?? number, number);
            }

            var changed = created || replacesScreening || firstChangedDay.HasValue || receipt != data.Receipts ||
                profileChanged;

            if (input.SubmissionId is { } key && await store.HasSubmissionAsync(subject.Id, key, token))
            {
                if (key != screening?.SubmissionId || changed) throw new MotorException("submission_conflict");
                return new(new(subject.Id, previous!.Status, key, person.PlanVersion), false);
            }
            if (!changed)
                return new(new(subject.Id, previous!.Status, screening?.SubmissionId, person.PlanVersion), false);
            if (input.Ver.HasValue && (created || input.Ver != person.PlanVersion))
                throw new MotorException("version_conflict");
            if (!created) person.PlanVersion++;
            else store.AddPerson(person);

            var approved = data.Approved;
            if (replacesScreening)
            {
                var stamp = screening is not null && now <= screening.RecordedAt ? screening.RecordedAt.AddTicks(10) : now;
                screening = NewScreening(person.PatientId, input.SubmissionId ?? Guid.NewGuid(), stamp, parq, nqs);
                store.AddScreening(screening);
                approved = false;
            }
            if (receipt is not null && receipt != data.Receipts)
                await store.LinkReceiptsAsync(subject.Id, receipt, now, token);
            data = new(person, screening, approved, receipt, logbook.Values.ToArray(), data.BirthDate)
            {
                PaceChanges = data.PaceChanges
            };
            var status = Status(person, data, day);
            if (status.Ok)
                adjustments = await PublishRevisionAsync(person, data, day, firstChangedDay ?? day, now,
                    journey?.Owner ?? actor.UserId, token, priorProfile);
            Audit(subject.Id, created ? "person.create" : request.Id.HasValue ? "person.update" : "person.upsert",
                now, journey?.Owner);
            return new(new(subject.Id, status, screening?.SubmissionId, person.PlanVersion), created);
        }, ct);
        EnqueueAfterWrite(result.Result.Id, adjustments);
        return result;
    }

    public Task<MotorPersonDto> ReadAsync(Guid id, CancellationToken ct) =>
        store.InTransactionAsync(true, async token =>
        {
            var (subject, person, data) = await ReadInputsAsync(id, write: false, token, track: true);
            var now = clock.GetUtcNow();
            SyncCalendar(subject, person, now);
            Audit(person.PatientId, "person.read", now);
            return ToPerson(subject, person, data, LocalDate(subject, now));
        }, ct);

    public Task<MotorPlanDto> ReadPlanAsync(Guid id, CancellationToken ct) =>
        MeasureAsync("annual", id, () => GetOrBuildPlanAsync(id, background: false, ct));

    // Solo el worker interno usa este camino. Nunca concede acceso HTTP ni modifica el perfil.
    public Task WarmPlanAsync(Guid id, CancellationToken ct) =>
        MeasureAsync("background", id, () => GetOrBuildPlanAsync(id, background: true, ct));

    private async Task<MotorPlanDto> GetOrBuildPlanAsync(Guid id, bool background, CancellationToken ct)
    {
        var inputs = background
            ? await store.InTransactionAsync(false, LoadPlanAsync, ct)
            : await store.InPlanReadAsync(LoadPlanAsync, ct);

        async Task<(Motor365Person person, MotorData data, int day, Motor365EngineParams? parameters,
            Motor365PlanSnapshot? snapshot, DateTimeOffset capturedAt, MotorServingCatalogs? catalogs)> LoadPlanAsync(CancellationToken token)
        {
            var subject = background
                ? await store.FindSubjectAsync(id, token) ?? throw new MotorException("person_not_found")
                : await SubjectAsync(id, write: false, token);
            var data = (await store.LoadAsync(id, tracked: !background, token)) with { BirthDate = subject.BirthDate };
            var person = data.Person ?? throw new MotorException("person_not_found");
            var capturedAt = clock.GetUtcNow();
            SyncCalendar(subject, person, capturedAt);
            var day = Day(person, LocalDate(subject, capturedAt));
            RequirePlan(Status(person, data, day));
            var parameters = await ServingParamsAsync(person.Goal, capturedAt, token);
            var catalogs = await ServingCatalogsAsync(person.Goal, capturedAt, token);
            RequireCompleteCatalogs(catalogs);
            if (person.EngineVer != WellnessEngine.ReferenceVersion ||
                (parameters is not null && parameters.EngineVer != person.EngineVer))
                throw new MotorException("service_unavailable");
            var snapshot = parameters is null || catalogs?.Governed == true ? null :
                await store.ReadSnapshotAsync(id, person.PlanVersion, parameters.Version, token);
            return (person, data, day, parameters, snapshot, capturedAt, catalogs);
        }

        var age = Age(inputs.person, inputs.data.BirthDate);
        var receipts = inputs.data.Receipts!;
        var snapshotPlan = ReadCachedPlan(inputs.snapshot, inputs.person, inputs.data.Screening!.SubmissionId,
            receipts, inputs.day, age);
        if (!background) Motor365Telemetry.Cache(snapshotPlan is not null);
        if (snapshotPlan is not null) return snapshotPlan;

        var calculation = Calculate(inputs.person, inputs.data, inputs.day, inputs.parameters, ct, catalogs: inputs.catalogs);
        var plan = new MotorPlanDto(id, inputs.day, inputs.person.PlanVersion,
            calculation.Result.Days.Select(d => MotorProjection.Day(d, calculation.Version)).ToArray(),
            inputs.person.EngineVer, calculation.Version);
        if (inputs.parameters is not null && inputs.catalogs?.Governed != true)
        {
            try
            {
                await store.SaveSnapshotAsync(new()
                {
                    PersonId = id, PlanVersion = plan.Ver, ParamsVersion = plan.ParamsVersion,
                    SubmissionId = inputs.data.Screening!.SubmissionId, EngineVer = plan.EngineVersion,
                    GeneratedAt = inputs.capturedAt,
                    PlanJson = JsonSerializer.Serialize(new SnapshotPayload(plan, age, EnergyCalculationRevision,
                        ExercisePolicyVersion, NutritionCalculationRevision,
                        [receipts.Terms.Id, receipts.Privacy.Id]), JsonSerializerOptions.Web),
                }, ct);
            }
            catch (DbException) when (!ct.IsCancellationRequested)
            {
                // Una escritura de caché no invalida el resultado calculado desde la fuente.
                Motor365Telemetry.CacheWriteFailed();
            }
        }
        return plan;
    }

    private static MotorPlanDto? ReadCachedPlan(Motor365PlanSnapshot? snapshot, Motor365Person person,
        Guid submissionId, MotorReceipts receipts, int day, int age)
    {
        if (snapshot is null || snapshot.SubmissionId != submissionId || snapshot.EngineVer != person.EngineVer) return null;
        try
        {
            var payload = JsonSerializer.Deserialize<SnapshotPayload>(snapshot.PlanJson, JsonSerializerOptions.Web);
            return payload is
                { Plan: { Days.Count: WellnessEngine.PlanLength } plan, ConsentReceiptIds: [var terms, var privacy],
                    EnergyCalculationRevision: EnergyCalculationRevision, ExercisePolicy: ExercisePolicyVersion,
                    NutritionCalculationRevision: NutritionCalculationRevision } &&
                payload.Age == age &&
                terms == receipts.Terms.Id && privacy == receipts.Privacy.Id &&
                plan.Id == person.PatientId && plan.Today == day && plan.Ver == person.PlanVersion &&
                plan.EngineVersion == person.EngineVer && plan.ParamsVersion == snapshot.ParamsVersion
                ? plan : null;
        }
        catch (JsonException) { return null; }
    }

    private const int ExercisePolicyVersion = 2;
    private sealed record SnapshotPayload(MotorPlanDto Plan, int? Age, int EnergyCalculationRevision, int ExercisePolicy,
        int NutritionCalculationRevision, Guid[] ConsentReceiptIds);

    internal Task<T> CalculateAsync<T>(Guid id, Func<MotorView, MotorCalculation, T> project, CancellationToken ct,
        int? requestedDay = null, string? readPermission = null, bool includeProjections = true, string operation = "calendar",
        bool includeCurrentWeek = false, int? historyDays = null) =>
        MeasureAsync(operation, id, async () =>
        {
            var inputs = await store.InPlanReadAsync(async token =>
            {
                var (subject, person, data) = await ReadInputsAsync(id, write: false, token, track: true, readPermission);
                var now = clock.GetUtcNow();
                SyncCalendar(subject, person, now);
                var dto = ToPerson(subject, person, data, LocalDate(subject, now));
                RequirePlan(dto.Status);
                ValidateRequestedDay(requestedDay, dto.Day);
                var parameters = await ServingParamsAsync(person.Goal, now, token);
                var catalogs = await ServingCatalogsAsync(person.Goal, now, token);
                var history = await ReadSyncWeeklyHistoryAsync(person.PatientId, requestedDay ?? dto.Day, historyDays, token);
                return (person, data, dto, parameters, catalogs, history);
            }, ct);
            var view = new MotorView(inputs.dto, inputs.dto.Day, inputs.data.Logs, inputs.history) { PaceChanges = inputs.data.PaceChanges };
            var result = project(view, Calculate(inputs.person, inputs.data, inputs.dto.Day,
                inputs.parameters, ct, includeProjections, includeCurrentWeek, inputs.catalogs));
            if (!includeProjections && inputs.parameters is not null && inputs.catalogs?.Governed != true) snapshots?.TryEnqueue(id);
            return result;
        });

    private Task<T> MeasureAsync<T>(string operation, Guid id, Func<Task<T>> work) =>
        telemetry is null ? work() : telemetry.MeasureAsync(operation, id, work);

    public Task<MotorCalendarDay> ReadCalendarDayAsync(Guid id, int? day, CancellationToken ct, int? historyDays = null, bool includeMenu = false) =>
        CalculateAsync(id, (view, computation) => ProjectCalendarDay(view, computation,
            computation.Result.Days[(day ?? view.Day) - 1], historyDays, includeMenu),
            ct, day, "Program.Profile360View", includeProjections: false, historyDays: historyDays);

    /// <summary>
    /// Días que siguen a hoy, con menú y ejercicio, para compartir la semana o el mes (AWA-249).
    /// Es una proyección: los cierres y pesajes que lleguen pueden cambiarla. No guarda nada.
    /// </summary>
    public Task<MotorUpcomingPlan> ReadUpcomingDaysAsync(Guid id, int days, CancellationToken ct) =>
        CalculateAsync(id, (view, computation) =>
        {
            var last = Math.Min(view.Day + days, WellnessEngine.PlanLength);
            var upcoming = Enumerable.Range(view.Day + 1, Math.Max(0, last - view.Day)).Select(number =>
            {
                var day = ProjectCalendarDay(view, computation, computation.Result.Days[number - 1],
                    historyDays: null, includeMenu: true);
                return new MotorUpcomingDay(number, view.Person.TodayLocalDate.AddDays(number - view.Day),
                    day.State, day.Nutrition, day.MealPlan, day.Exercise);
            }).ToArray();
            return new MotorUpcomingPlan(view.Day, view.Person.TodayLocalDate, upcoming);
        }, ct, readPermission: "Program.Profile360View", includeProjections: true, operation: "upcoming");

    /// <summary>Compara un plan con un borrador sin guardar proyecciones ni modificar su historial.</summary>
    public async Task<MotorParameterImpactPreview> PreviewParameterImpactAsync(Guid id, Guid draftId, CancellationToken ct)
    {
        if (actor.IsApp) throw new MotorException("forbidden");
        if (publication is null) throw new MotorException("draft_not_found");

        // Un solo snapshot de lectura para el plan, el borrador, la revisión efectiva y sus catálogos.
        var input = await store.InTransactionAsync(false, async token =>
        {
            var (subject, person, data) = await ReadInputsAsync(id, write: false, token,
                readPermission: "Program.Profile360View");
            var now = clock.GetUtcNow();
            SyncCalendar(subject, person, now);
            var day = Day(person, LocalDate(subject, now));
            RequirePlan(Status(person, data, day));
            var (draft, status, prospective) = await publication.ReadPreviewDraftAsync(draftId, person.Goal, now, token);
            var current = await ServingParamsAsync(person.Goal, now, token);
            var catalogs = await ServingCatalogsAsync(person.Goal, now, token);
            return (person, data, day, current, prospective, catalogs, draft.BaseVersion, draft.Hash, status);
        }, ct);

        var last = Math.Min(input.day + 7, WellnessEngine.PlanLength);
        var before = Calculate(input.person, input.data, input.day, input.current, ct,
            catalogs: input.catalogs, throughDay: last);
        var after = Calculate(input.person, input.data, input.day, input.prospective, ct,
            catalogs: input.catalogs, throughDay: last);
        var days = Enumerable.Range(input.day, last - input.day + 1)
            .Select(day => new MotorParameterImpactDay(day, Targets(before, day), Targets(after, day))).ToArray();
        return new(draftId, input.Hash, input.status, input.BaseVersion, before.Version, after.Version,
            input.person.Goal != WellnessGoal.Tone, days);

        static MotorParameterImpactTargets Targets(MotorCalculation calculation, int day)
        {
            var value = calculation.Result.Days[day - 1];
            var nutrition = new MotorNutritionTargets(value.Targets.Kcal, value.Targets.Protein, value.Targets.Carbs,
                value.Targets.Fat, value.FiberGrams, value.WaterMl);
            var exerciseUnavailable = calculation.Catalogs?.Unavailable?.Contains(MotorContentBundles.Exercise) == true;
            return new(nutrition, value.Mode == WellnessMode.Break,
                exerciseUnavailable ? null : value.Exercise.Deload, exerciseUnavailable ? null : value.Exercise.Minutes);
        }
    }

    public Task<StaffExerciseDay> ReadStaffExerciseDayAsync(Guid id, int? day, CancellationToken ct) =>
        CalculateAsync(id, (view, computation) =>
        {
            var value = computation.Result.Days[(day ?? view.Day) - 1];
            var recorded = view.Logs.SingleOrDefault(log => log.Day == value.Day);
            var projected = ProjectCalendarDay(view, computation, value, historyDays: null, includeMenu: false);
            var exercise = projected.Exercise is { Items.Count: > 0 } session
                ? new StaffExercisePrescription(session.Minutes,
                    session.Items.Select(x => new StaffExerciseItem(x.Id, x.Minutes, x.Description)).ToArray())
                : null;
            var appLog = recorded is null ? null
                : new StaffExerciseAppLog(recorded.CompletedExercise, recorded.Adherence, recorded.Symptoms);
            // Mismo día y fecha nominal que el cierre de Motor 365. No se modifica ningún cierre.
            return new StaffExerciseDay(value.Day, view.Day,
                recorded?.LogDate ?? view.Person.StartDate.AddDays(value.Day - 1), view.Person.Ver, exercise, appLog);
        }, ct, day, "Program.Profile360View", includeProjections: false);

    public Task<(MotorCalendarDay Day, MotorPlanOverview Overview)> ReadOverviewAsync(Guid id, CancellationToken ct) =>
        CalculateAsync(id, (view, calculation) =>
        {
            var today = calculation.Result.Days[view.Day - 1];
            return (ProjectCalendarDay(view, calculation, today, historyDays: null, includeMenu: true),
                MotorProjection.Overview(view, calculation));
        }, ct, readPermission: "Program.Profile360View", includeProjections: false,
            operation: "overview", includeCurrentWeek: true);

    internal static MotorCalendarDay ProjectCalendarDay(MotorView view, MotorCalculation computation,
        WellnessDay value, int? historyDays, bool includeMenu)
    {
        var recorded = computation.Profile.Logs.ContainsKey(value.Day);
        var streak = value.Streak ?? (value.Day > 1 ? computation.Result.Days[value.Day - 2].Streak : null) ?? 0;
        var state = value.Paused ? "paused" : value.Mode == WellnessMode.Maintain ? "maint" : "active";
        return new(value.Day, view.Day, view.Person.TodayLocalDate, view.Person.StartDate,
            view.Person.TimeZoneId, state, recorded ? "recorded" : value.Past ? "missing" : "open",
            recorded || value.Past ? value.Log.Adherence : null, value.Log.MeasuredWeightKg, streak,
            computation.Version, computation.Catalogs?.Unavailable?.Contains(MotorContentBundles.Exercise) == true
                ? null : MotorProjection.ExerciseSession(value, computation.Profile.ExerciseCatalog),
            new(value.Targets.Kcal, value.Targets.Protein, value.Targets.Carbs, value.Targets.Fat,
                value.FiberGrams, value.WaterMl))
        {
            Objective = new(view.Person.Goal, view.Person.W0, view.Person.Target),
            Why = MotorProjection.Reasons(value),
            RequiresLiveContentReview = computation.RequiresLiveContentReview,
            ContentVersions = computation.Catalogs?.Versions,
            UnavailableContent = computation.Catalogs?.Unavailable,
            LighterDinner = value.LighterDinner,
            Sync = historyDays is { } window ? ProjectSync(view, computation, value.Day, window) : null,
            MealPlan = includeMenu && computation.Catalogs?.Unavailable?.Contains(MotorContentBundles.Food) != true
                ? MotorProjection.MealPlan(computation.Profile, value) : null,
        };
    }

    // Vita already checked chat consent. Bind the subject to that user again inside the read transaction.
    internal Task<(MotorCalendarDay Day, IReadOnlyList<MotorOverviewExerciseDay> Week)?> VitaDayAsync(
        Guid id, Guid userId, IWellnessPlanGate gate, MotorAiAdjustments? ai, CancellationToken ct, bool yesterday = false) =>
        store.InTransactionAsync<(MotorCalendarDay, IReadOnlyList<MotorOverviewExerciseDay>)?>(false, async token =>
        {
            var subject = await store.FindSubjectAsync(id, token);
            if (userId == Guid.Empty || subject?.Id != id || subject.UserId != userId)
                throw new MotorException("forbidden");
            var data = (await store.LoadAsync(id, false, token)) with { BirthDate = subject.BirthDate };
            if (data.Person is not { } person) return null;
            if (await gate.CheckAsync(id, token) is not null) throw new MotorException("plan_locked");
            var now = clock.GetUtcNow();
            SyncCalendar(subject, person, now);
            var dto = ToPerson(subject, person, data, LocalDate(subject, now));
            RequirePlan(dto.Status);
            var parameters = await ServingParamsAsync(person.Goal, now, token);
            var catalogs = await ServingCatalogsAsync(person.Goal, now, token);
            var calculation = Calculate(person, data, dto.Day, parameters, token, includeProjections: false,
                includeCurrentWeek: true, catalogs: catalogs);
            var view = new MotorView(dto, dto.Day, data.Logs, null);
            if (yesterday && dto.Day <= 1) return null;
            var today = calculation.Result.Days[dto.Day - (yesterday ? 2 : 1)];
            var day = ai is { Enabled: true }
                ? await ai.EffectiveDayAsync(id, new(view, calculation, today), 7, true, token)
                : ProjectCalendarDay(view, calculation, today, 7, true);
            return (day, MotorProjection.Overview(view, calculation).Week);
        }, ct);

    internal Task<T> WithAiDayAsync<T>(Guid id, int? requestedDay, bool write,
        Func<MotorAiBase, CancellationToken, Task<T>> operation, CancellationToken ct, int? historyDays = null)
    {
        return write ? store.InConditionalLogWriteAsync(LoadAsync, ct) : store.InPlanReadAsync(LoadAsync, ct);

        async Task<T> LoadAsync(CancellationToken token)
        {
            var (subject, person, data) = await ReadInputsAsync(id, write: false, token, track: true,
                readPermission: "Program.Profile360View");
            var now = clock.GetUtcNow();
            SyncCalendar(subject, person, now);
            var view = ToPerson(subject, person, data, LocalDate(subject, now));
            RequirePlan(view.Status);
            ValidateRequestedDay(requestedDay, view.Day);
            var parameters = await ServingParamsAsync(person.Goal, now, token);
            var catalogs = await ServingCatalogsAsync(person.Goal, now, token);
            if (write) RequireCompleteCatalogs(catalogs);
            var calculation = Calculate(person, data, view.Day, parameters, token, includeProjections: false, catalogs: catalogs);
            var through = requestedDay ?? view.Day;
            var history = await ReadSyncWeeklyHistoryAsync(person.PatientId, through, historyDays, token);
            return await operation(new(new(view, view.Day, data.Logs, history), calculation,
                calculation.Result.Days[through - 1]), token);
        }
    }

    private static MotorSyncSnapshot ProjectSync(MotorView view, MotorCalculation computation, int throughDay, int windowDays)
    {
        var fromDay = Math.Max(1, throughDay - windowDays + 1);
        var logs = view.Logs.Where(log => log.Day >= fromDay && log.Day <= throughDay)
            .OrderBy(log => log.Day)
            .Select(log => new MotorSyncLog(log.Day, log.LogDate, log.Adherence, log.WeightKg, log.WaistCm, log.CompletedExercise))
            .ToArray();
        var computed = computation.Result.Events.Where(item => item.Day >= fromDay && item.Day <= throughDay);
        var history = view.WeeklyHistory;
        if (history is null)
            return new(view.Person.Id, fromDay, throughDay, logs,
                computed.Select(item => MotorProjection.Event(item, computation.Version)).ToArray());

        var savedDays = history.Select(row => row.Day).ToHashSet();
        var events = computed.Where(item => !IsWeekly(item.Kind) || !savedDays.Contains(item.Day))
            .Select(item => MotorProjection.Event(item, computation.Version))
            .Concat(history.Select(MotorProjection.Event)).OrderBy(item => item.D).ToArray();
        return new(view.Person.Id, fromDay, throughDay, logs, events);
    }

    private static bool IsWeekly(string kind) => kind is "sin" or "ajuste";

    private async Task<bool> KeepsRecordedWeeklyHistoryAsync(CancellationToken ct) =>
        publication is not null && await publication.LegacyWriteBlockedAsync(ct);

    private async Task<IReadOnlyList<Motor365EngineEvent>?> ReadSyncWeeklyHistoryAsync(
        Guid id, int throughDay, int? historyDays, CancellationToken ct)
    {
        if (historyDays is not { } days || !await KeepsRecordedWeeklyHistoryAsync(ct)) return null;
        return await store.ReadEffectiveWeeklyEventsAsync(id, Math.Max(1, throughDay - days + 1), throughDay, ct);
    }

    private static void ValidateRequestedDay(int? requested, int today)
    {
        if (requested is < 1 or > WellnessEngine.PlanLength) throw new MotorException("bad_day");
        if (requested > today) throw new MotorException("future_day", issues: [new("future_day", "day")]);
    }

    public Task<IReadOnlyList<MotorEventDto>> ReadEventsAsync(Guid id, CancellationToken ct, bool weeklyOnly = false) =>
        MeasureAsync("events", id, () => store.InConditionalLogWriteAsync<IReadOnlyList<MotorEventDto>>(async token =>
        {
            var (subject, person, data) = await ReadInputsAsync(id, write: false, token, track: true,
                readPermission: weeklyOnly ? "Program.Profile360View" : null);
            var now = clock.GetUtcNow();
            SyncCalendar(subject, person, now);
            var day = Day(person, LocalDate(subject, now));
            RequirePlan(Status(person, data, day));
            var parameters = await ServingParamsAsync(person.Goal, now, token);
            var calculation = Calculate(person, data, day, parameters, token, includeProjections: false);
            var weekly = calculation.Result.Events.Where(e => IsWeekly(e.Kind)).ToArray();
            if (await KeepsRecordedWeeklyHistoryAsync(token))
            {
                // Una publicación global recalcula el plan, pero no reemplaza una decisión ya registrada.
                var history = await store.ReadEffectiveWeeklyEventsAsync(id, 1, day, token);
                var savedDays = history.Select(row => row.Day).ToHashSet();
                var missingDays = weekly.Where(e => !savedDays.Contains(e.Day)).ToArray();
                if (missingDays.Length > 0 && parameters is null)
                    store.AddParams(MotorParameterVersions.Initial(now, actor.UserId!.Value));
                var newRows = missingDays.Select(e => EventEntry(person, MotorProjection.Event(e, calculation.Version), now)).ToArray();
                if (newRows.Length > 0) store.AddEvents(newRows);
                var effective = history.Concat(newRows).Select(MotorProjection.Event);
                if (!weeklyOnly)
                    effective = effective.Concat(calculation.Result.Events.Where(e => !IsWeekly(e.Kind))
                        .Select(e => MotorProjection.Event(e, calculation.Version)));
                return effective.OrderBy(e => e.D).ToArray();
            }

            if (weekly.Length == 0)
                return weeklyOnly ? [] : calculation.Result.Events.Select(e => MotorProjection.Event(e, calculation.Version)).ToArray();

            // Una semana vencida sin cierre también genera una decisión. Materializarla
            // al consultar el historial, con la misma transacción serializable del cierre.
            if (parameters is null)
                store.AddParams(MotorParameterVersions.Initial(now, actor.UserId!.Value));

            var persisted = (await store.ReadWeeklyEventsAsync(id, person.PlanVersion, calculation.Version, token))
                .ToLookup(MotorProjection.Event);
            var missing = new List<Motor365EngineEvent>();
            var result = new List<MotorEventDto>();
            foreach (var e in calculation.Result.Events)
            {
                var view = MotorProjection.Event(e, calculation.Version);
                if (e.Kind is "sin" or "ajuste")
                {
                    var entry = persisted[view].FirstOrDefault();
                    if (entry is null)
                    {
                        entry = EventEntry(person, view, now);
                        missing.Add(entry);
                    }
                    result.Add(MotorProjection.Event(entry));
                }
                else if (!weeklyOnly) result.Add(view);
            }
            if (missing.Count > 0) store.AddEvents(missing);
            return result;
        }, ct));

    public async Task<MotorLogResult> CloseDayAsync(PutMotorLog request, CancellationToken ct)
    {
        int? adjustments = null;
        Guid? closedPatient = null;
        async Task<MotorLogResult> CloseInTransactionAsync(CancellationToken token)
        {
            adjustments = null;
            closedPatient = null;
            var (subject, person, data) = await ReadInputsAsync(request.Id, write: true, token);
            (adjustments, closedPatient) = await ApplyClosureAsync(request, subject, person, data,
                actor.UserId, actor.IsApp, null, token);
            return new MotorLogResult(true, person.PlanVersion);
        }

        var result = request.CreateIfAbsent
            ? await store.InConditionalLogWriteAsync(CloseInTransactionAsync, ct)
            : await store.InTransactionAsync(true, CloseInTransactionAsync, ct);
        EnqueueAfterWrite(request.Id, adjustments);
        await EnqueueCheckinWrapAsync(closedPatient, ct);
        return result;
    }

    private async Task<(int? Adjustments, Guid? Closed)> ApplyClosureAsync(PutMotorLog request,
        MotorSubject subject, Motor365Person person, MotorData data, Guid? owner, bool isApp,
        DateOnly? expectedDate, CancellationToken token)
    {
        int? adjustments = null;
        Guid? closedPatient = null;
        var now = clock.GetUtcNow();
        SyncCalendar(subject, person, now);
        var localDate = LocalDate(subject, now);
        var day = Day(person, localDate);
        if (expectedDate.HasValue && (expectedDate.Value != localDate || request.Day != day))
            throw new MotorException("version_conflict");
        if (data.Receipts is null) RequirePlan(Status(person, data, day));
        var logs = data.Logs.ToDictionary(log => log.Day);
        var priorProfile = publication is not null ? RecordedProfile(person, data, day) : null;
        if (ApplyLog(person, day, logs, request.Day, request.Input, request.CreateIfAbsent))
        {
            person.PlanVersion++;
            var revision = data with { Logs = logs.Values.ToArray() };
            if (Status(person, revision, day).Ok)
                adjustments = await PublishRevisionAsync(person, revision, day, request.Day, now, owner, token, priorProfile);
            Audit(person.PatientId, "log.put", now, owner);
        }
        if (protocolRewards is not null && isApp)
            await protocolRewards.CloseMotorDayAsync(person.PatientId, request.Day,
                localDate.AddDays(request.Day - day), subject.Timezone, token);
        // Solo el check-in de HOY cerrado por el propio paciente dispara el cierre de Vita.
        if (isApp && request.Day == day) closedPatient = person.PatientId;
        return (adjustments, closedPatient);
    }

    // El almacén de Vita controla la transacción serializable del recibo y el consentimiento.
    public async Task<int?> CloseVitaDayInTransactionAsync(Guid patient, Guid owner, DateOnly date,
        int day, WellnessLogInput input, IWellnessPlanGate gate, CancellationToken ct)
    {
        var subject = await store.FindSubjectAsync(patient, ct);
        if (owner == Guid.Empty || subject?.UserId != owner || subject.Id != patient || !input.IsValid())
            throw new MotorException("forbidden");
        if (await gate.CheckAsync(patient, ct) is not null) throw new MotorException("plan_locked");
        var data = (await store.LoadAsync(patient, true, ct)) with { BirthDate = subject.BirthDate };
        var person = data.Person ?? throw new MotorException("person_not_found");
        var log = new MotorLogInput(input.Adherence, input.SleepHours, input.Energy, input.Pain,
            input.Symptoms.ToArray(), input.WeightKg, input.WaistCm, input.CompletedExercise ? 1 : 0);
        var result = await ApplyClosureAsync(new(patient, day, log, true), subject, person, data, owner, true, date, ct);
        return result.Adjustments;
    }

    public Task VitaDayCommittedAsync(Guid patient, int? adjustments, CancellationToken ct)
    {
        EnqueueAfterWrite(patient, adjustments);
        return EnqueueCheckinWrapAsync(patient, ct);
    }

    /// <summary>
    /// Encola <c>checkin_wrap</c> de Vita proactiva tras confirmar el cierre.
    /// Best-effort: el check-in ya está guardado y un fallo aquí nunca lo revierte.
    /// </summary>
    private async Task EnqueueCheckinWrapAsync(Guid? patientId, CancellationToken ct)
    {
        if (proactiveQueue is null || patientId is not { } id) return;
        try
        {
            await proactiveQueue.EnqueueAsync(id,
                CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog.CheckinWrap, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (logger is not null)
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(logger,
                    "Vita proactiva: no se encoló checkin_wrap ({ErrorType})", ex.GetType().Name);
        }
    }

    private void EnqueueAfterWrite(Guid id, int? adjustments)
    {
        if (adjustments is not { } count) return;
        Motor365Telemetry.Applied(count);
        snapshots?.TryEnqueue(id);
    }

    private async Task<MotorSubject> SubjectAsync(Guid? requested, bool write, CancellationToken ct, string? readPermission = null)
    {
        var user = actor.UserId ?? throw new MotorException("forbidden");
        Guid id;
        if (actor.IsApp)
        {
            id = await scope.EnsureSelfAsync(user, ct);
            if (requested.HasValue && requested != id) throw new MotorException("person_not_found");
        }
        else
        {
            id = requested ?? throw new MotorException("invalid_request", issues: [new("invalid_field", "id")]);
            await scope.EnsureAsync(id, write ? "Wellness.Manage" : readPermission ?? "Wellness.View", ct);
        }
        return await store.FindSubjectAsync(id, ct) ?? throw new MotorException("person_not_found");
    }

    private async Task<(MotorSubject Subject, Motor365Person Person, MotorData Data)> ReadInputsAsync(
        Guid id, bool write, CancellationToken ct, bool track = false, string? readPermission = null)
    {
        var subject = await SubjectAsync(id, write, ct, readPermission);
        var data = (await store.LoadAsync(id, write || track, ct)) with { BirthDate = subject.BirthDate };
        return (subject, data.Person ?? throw new MotorException("person_not_found"), data);
    }

    private async Task<int> PublishRevisionAsync(
        Motor365Person person, MotorData data, int day, int firstObservedDay, DateTimeOffset now, Guid? actorUserId,
        CancellationToken ct, WellnessProfile? priorProfile)
    {
        var parameters = await ServingParamsAsync(person.Goal, now, ct);
        if (parameters is null)
        {
            parameters = MotorParameterVersions.Initial(now, actorUserId!.Value);
            store.AddParams(parameters);
        }
        var calculation = Calculate(person, data, day, parameters, ct, includeProjections: false);
        var events = calculation.Result.Events.AsEnumerable();
        if (await KeepsRecordedWeeklyHistoryAsync(ct))
        {
            var history = await store.ReadEffectiveWeeklyEventsAsync(person.PatientId, 1, day, ct);
            var savedDays = history.Select(row => row.Day).ToHashSet();
            if (savedDays.Count > 0)
            {
                // Compare both inputs under the same parameters. Otherwise an unrelated check-in
                // edit could replace a recorded decision solely because parameters were published.
                var previous = priorProfile is not null && savedDays.Any(savedDay => savedDay >= firstObservedDay)
                    ? WellnessEngine.EvaluateRecordedTimeline(priorProfile with { Parameters = calculation.Profile.Parameters },
                        ct, includeProjections: false).Events.Where(e => IsWeekly(e.Kind)).ToDictionary(e => e.Day)
                    : null;
                events = events.Where(item => !IsWeekly(item.Kind) || !savedDays.Contains(item.Day) ||
                    (item.Day >= firstObservedDay && previous is not null &&
                        (!previous.TryGetValue(item.Day, out var prior) || prior != item)));
            }
        }
        store.AddEvents(events.Select(e =>
            EventEntry(person, MotorProjection.Event(e, calculation.Version), now)));
        // Las fechas previas a una revisión conservan la decisión que ya quedó registrada.
        var pauseDays = calculation.Result.Days
            .Where(item => item.Day >= firstObservedDay && item.Day <= day)
            .Select(item => new Motor365PauseDay
            {
                PersonId = person.PatientId, Day = item.Day, Date = person.StartDate.AddDays(item.Day - 1),
                Scheduled = item.Mode == WellnessMode.Break, SafetyExercise = item.Paused, PlanVersion = person.PlanVersion
            }).ToArray();
        await store.SavePauseDaysAsync(person.PatientId, pauseDays, parameters, now, ct);
        return calculation.Result.Events.Count(e => e.Day == day && e.Kind == "ajuste");
    }

    private Task<Motor365EngineParams?> ServingParamsAsync(WellnessGoal goal, DateTimeOffset now, CancellationToken ct) =>
        publication is null ? store.FindParamsAsync(null, ct) : publication.ServingParamsAsync(goal, now, ct);

    private async Task<MotorServingCatalogs?> ServingCatalogsAsync(WellnessGoal goal, DateTimeOffset now, CancellationToken ct) =>
        publication is null ? null : await publication.ServingCatalogsAsync(goal, now, ct);

    internal static void RequireCompleteCatalogs(MotorServingCatalogs? catalogs)
    {
        if (catalogs?.Unavailable is { Count: > 0 }) throw Motor365ContentPublication.ContentUnavailable();
    }

    private static Motor365EngineEvent EventEntry(Motor365Person person, MotorEventDto view, DateTimeOffset now) => new()
    {
        PersonId = person.PatientId, Day = view.D, PlanVersion = person.PlanVersion,
        ParamsVersion = view.ParamsVersion, EngineVer = view.EngineVersion, Kind = view.K,
        CalorieDelta = (decimal?)view.Delta, RatePercent = (decimal?)view.Rate,
        MessageEs = view.Es, MessageEn = view.En, OccurredAt = now,
    };

    private static MotorCalculation Calculate(Motor365Person person, MotorData data, int day,
        Motor365EngineParams? stored, CancellationToken ct, bool includeProjections = true, bool includeCurrentWeek = false,
        MotorServingCatalogs? catalogs = null, int? throughDay = null)
    {
        if (person.EngineVer != WellnessEngine.ReferenceVersion)
            throw new MotorException("service_unavailable");
        var version = stored?.Version ?? WellnessEngine.ReferenceParametersVersion;
        var profile = RecordedProfile(person, data, day) with
        {
            Parameters = MotorParameterVersions.Read(stored),
            FoodCatalog = catalogs?.Food,
            ExerciseCatalog = catalogs?.Exercise,
        };
        throughDay ??= includeCurrentWeek ? ((day + 6) / 7) * 7 : null;
        return new(profile, WellnessEngine.EvaluateRecordedTimeline(profile, ct, includeProjections, throughDay), version,
            stored?.RequiresLiveContentReview == true || catalogs?.Governed == true, catalogs);
    }

    private static WellnessProfile RecordedProfile(Motor365Person person, MotorData data, int day) =>
        WithPaceHistory(Profile(person, day, data.BirthDate), person, data.PaceChanges) with
        {
            Logs = data.Logs.ToDictionary(log => log.Day, log =>
                new WellnessDailyLog((double)log.Adherence, (double)log.SleepHours, log.Energy, log.Pain,
                    (double?)log.WeightKg, log.CompletedExercise)
                { Symptoms = log.Symptoms, MeasuredWaistCm = log.WaistCm }),
        };

    private static WellnessProfile Profile(Motor365Person person, int day, DateTime? birth) =>
        new(person.Sex, Age(person, birth), (double)person.HeightCm,
            (double)person.InitialWeightKg, (double)person.InitialWaistCm, (double?)person.TargetWeightKg,
            person.ActivityLevel, person.Goal, day, BinaryPrimitives.ReadUInt32LittleEndian(person.PatientId.ToByteArray()))
        {
            Pace = person.Pace, FitnessLevel = person.FitnessLevel,
            Vegetarian = person.Vegetarian, LactoseFree = person.LactoseFree,
        };

    private static MotorStatus Status(Motor365Person person, MotorData data, int day)
    {
        if (data.Receipts is null) return Block("terms", "Falta confirmar los términos vigentes.", "Confirm the current terms to continue.");
        if (data.Screening is not { HasCompleteAnswers: true } screening)
            return Block("unanswered", "Faltan respuestas en el formulario.", "Complete the remaining answers.");
        if (WellnessEngine.CheckBlock(Profile(person, day, data.BirthDate)) is { } block)
            return block.Code == "age"
                ? Block("age", "El programa está disponible para mayores de 18 años.", "The program is available to adults aged 18 and over.")
                : Block("bmi", "Revisa los datos y el objetivo para continuar.", "Review your details and goal to continue.");
        if (!data.Approved && (ReadParq(screening)!.Contains((short?)1) || ReadNqs(screening)!.Contains((short?)1)))
            return Block("doctor", "El formulario está pendiente de revisión.", "Your form is awaiting review.");
        return new(true);

        static MotorStatus Block(string code, string es, string en) => new(false, code, es, new(es, en));
    }

    private static MotorException Gate(string field) =>
        new("eligibility_required", issues: [new("terms", field, 6)]);

    private static void RequirePlan(MotorStatus status)
    {
        if (!status.Ok) throw new MotorException("plan_locked", status);
    }

    private bool ApplyLog(Motor365Person person, int today, Dictionary<int, Motor365DailyLog> logs, int day, MotorLogInput input,
        bool createIfAbsent = false)
    {
        ValidateRequestedDay(day, today);
        input = input with { Adh = Decimal.Round(input.Adh!.Value, 4, MidpointRounding.AwayFromZero),
            Sleep = Decimal.Round(input.Sleep!.Value, 2, MidpointRounding.AwayFromZero),
            W = input.W is decimal w ? Decimal.Round(w, 2, MidpointRounding.AwayFromZero) : null,
            Waist = input.Waist is decimal waist ? Decimal.Round(waist, 2, MidpointRounding.AwayFromZero) : null,
            Sym = (input.Sym ?? []).Distinct().Order(StringComparer.Ordinal).ToArray() };
        if (logs.TryGetValue(day, out var log) && LogInput(log) with { Sym = null } == input with { Sym = null, Ex = input.Ex ?? 0 }
            && log.Symptoms.SequenceEqual(input.Sym ?? []))
            return false;
        if (log is not null && createIfAbsent)
            throw new MotorException("log_already_recorded");
        if (log is null)
        {
            log = new() { PersonId = person.PatientId, Day = day, LogDate = person.StartDate.AddDays(day - 1) };
            logs.Add(day, log);
            store.AddLog(log);
        }
        log.Adherence = input.Adh!.Value;
        log.SleepHours = input.Sleep!.Value;
        log.Energy = input.Energy!.Value;
        log.Pain = input.Pain!.Value;
        log.Symptoms = input.Sym ?? [];
        log.WeightKg = input.W;
        log.WaistCm = input.Waist;
        log.CompletedExercise = input.Ex == 1;
        return true;
    }

    private static MotorLogInput LogInput(Motor365DailyLog log) =>
        new(log.Adherence, log.SleepHours, log.Energy, log.Pain, log.Symptoms,
            log.WeightKg, log.WaistCm, log.CompletedExercise ? 1 : 0);

    private static void ApplyProfile(Motor365Person p, MotorPersonInput input)
    {
        if (input.Sex is { } sex) p.Sex = sex == "F" ? WellnessSex.Female : WellnessSex.Male;
        if (input.Age is { } age) p.BirthYear = p.StartDate.Year - age;
        p.HeightCm = input.H ?? p.HeightCm;
        p.InitialWeightKg = input.W0 ?? p.InitialWeightKg;
        p.InitialWaistCm = input.Waist0 ?? p.InitialWaistCm;
        p.TargetWeightKg = input.Target ?? p.TargetWeightKg;
        p.ActivityLevel = input.Act ?? p.ActivityLevel;
        p.Goal = input.Goal switch { "bajar" => WellnessGoal.LoseWeight, "masa" => WellnessGoal.GainMuscle, "def" => WellnessGoal.Tone, _ => p.Goal };
        p.Pace = input.Pace switch { "s" => WellnessPace.Slow, "m" => WellnessPace.Moderate, "max" => WellnessPace.Maximum, _ => p.Pace };
        if (input.Veg.HasValue) p.Vegetarian = input.Veg == 1;
        if (input.Nolac.HasValue) p.LactoseFree = input.Nolac == 1;
    }

    private static bool ProfileChanged(Motor365Person p, MotorPersonDto before, DateTime? birth) =>
        p.Sex != (before.Sex == "F" ? WellnessSex.Female : WellnessSex.Male) ||
        Age(p, birth) != before.Age || p.HeightCm != before.H ||
        p.InitialWeightKg != before.W0 || p.InitialWaistCm != before.Waist0 ||
        p.TargetWeightKg != before.Target || p.ActivityLevel != before.Act ||
        Goal(p.Goal) != before.Goal || Pace(p.Pace) != before.Pace ||
        p.Vegetarian != (before.Veg == 1) || p.LactoseFree != (before.Nolac == 1);

    private static MotorPersonDto ToPerson(MotorSubject subject, Motor365Person p, MotorData data, DateOnly local)
    {
        var day = Day(p, local);
        return new(p.PatientId, subject.Name, p.Sex == WellnessSex.Female ? "F" : "M",
            Age(p, data.BirthDate), p.HeightCm, p.InitialWeightKg, p.InitialWaistCm,
            p.TargetWeightKg, p.ActivityLevel, Goal(p.Goal), Pace(p.Pace),
            p.Vegetarian ? 1 : 0, p.LactoseFree ? 1 : 0, ReadParq(data.Screening), ReadNqs(data.Screening),
            data.Approved, data.Approved, data.Receipts is { } receipts ? new(receipts.Terms.AcceptedAt, receipts.Terms.Version) : null,
            p.StartDate, day, p.PlanVersion, data.Screening?.SubmissionId, Status(p, data, day),
            data.Logs.ToDictionary(l => l.Day, LogInput))
        { TodayLocalDate = local, TimeZoneId = subject.Timezone };
    }

    private static int Age(Motor365Person person, DateTime? birth)
    {
        if (birth is not { } known) return person.StartDate.Year - person.BirthYear;
        var date = DateOnly.FromDateTime(known);
        if (date > person.StartDate) return 0;
        var years = person.StartDate.Year - date.Year;
        return date.AddYears(years) > person.StartDate ? years - 1 : years;
    }

    private static string Goal(WellnessGoal goal) => goal switch { WellnessGoal.LoseWeight => "bajar", WellnessGoal.GainMuscle => "masa", _ => "def" };
    private static string Pace(WellnessPace pace) => pace switch { WellnessPace.Slow => "s", WellnessPace.Maximum => "max", _ => "m" };
    private static int Day(Motor365Person p, DateOnly local) =>
        Math.Clamp((p.CalendarAnchorDay ?? 1) + local.DayNumber - (p.CalendarAnchorDate ?? p.StartDate).DayNumber,
            1, WellnessEngine.PlanLength);

    internal static MotorDayCheckin ProjectDayCheckin(MotorSubject subject, MotorData data, DateTimeOffset now)
    {
        var person = data.Person!;
        var calendar = CurrentCalendar(subject, person, now);
        var local = LocalDate(subject, now);
        var day = calendar.AnchorDay + local.DayNumber - calendar.AnchorLocalDate.DayNumber;
        return new(day, day is >= 1 and <= WellnessEngine.PlanLength
            && Status(person, data, day).Ok && !data.Logs.Any(log => log.Day == day));
    }

    private static void SyncCalendar(MotorSubject subject, Motor365Person person, DateTimeOffset now)
    {
        var current = CurrentCalendar(subject, person, now);
        person.CalendarTimeZoneId = current.TimeZoneId;
        person.CalendarAnchorDate = current.AnchorLocalDate;
        person.CalendarAnchorDay = current.AnchorDay;
    }

    private static WellnessPlanCalendar CurrentCalendar(MotorSubject subject, Motor365Person person, DateTimeOffset now)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(subject.Timezone, out _))
            throw new MotorException("service_unavailable");
        var previous = new WellnessPlanCalendar(person.StartDate, person.CalendarTimeZoneId ?? subject.Timezone,
            person.CalendarAnchorDate ?? person.StartDate, person.CalendarAnchorDay ?? 1);
        return WellnessPlanService.ChangeTimeZone(previous, subject.Timezone, now);
    }

    private static DateOnly LocalDate(MotorSubject subject, DateTimeOffset now)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(subject.Timezone, out var timeZone))
            throw new MotorException("service_unavailable");
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timeZone).DateTime);
    }

    private static Motor365Screening NewScreening(Guid id, Guid key, DateTimeOffset stamp, short?[] p, short?[] n) =>
        new() { PersonId = id, SubmissionId = key, RecordedAt = stamp, ParQ1 = p[0], ParQ2 = p[1],
            ParQ3 = p[2], ParQ4 = p[3], ParQ5 = p[4], ParQ6 = p[5], ParQ7 = p[6],
            Nqs1 = n[0], Nqs2 = n[1], Nqs3 = n[2], Nqs4 = n[3], Nqs5 = n[4], Nqs6 = n[5] };

    private static short?[]? ReadParq(Motor365Screening? s) => s is null ? null : [s.ParQ1, s.ParQ2, s.ParQ3, s.ParQ4, s.ParQ5, s.ParQ6, s.ParQ7];
    private static short?[]? ReadNqs(Motor365Screening? s) => s is null ? null : [s.Nqs1, s.Nqs2, s.Nqs3, s.Nqs4, s.Nqs5, s.Nqs6];

    private void Audit(Guid id, string action, DateTimeOffset now, Guid? userId = null) =>
        store.AddAudit(new() { PersonId = id, Action = action, OccurredAt = now, ActorUserId = userId ?? actor.UserId });
}
