using System.Text.Json;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Wellness365;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CoppAddresd.UnitTests.Wellness365;

public sealed class Motor365ParameterImpactTests
{
    private readonly Guid patient = Guid.NewGuid();
    private readonly Guid staff = Guid.NewGuid();
    private readonly IMotor365Store store = Substitute.For<IMotor365Store>();
    private readonly IMotor365ContentStore content = Substitute.For<IMotor365ContentStore>();
    private readonly IMotor365Actor actor = Substitute.For<IMotor365Actor>();
    private readonly IPatientScopeGuard scope = Substitute.For<IPatientScopeGuard>();
    private readonly TimeProvider clock = new TestClock();
    private readonly Motor365ContentPublication publication;
    private readonly MotorPeople people;
    private Motor365ParameterDraft? row;

    public Motor365ParameterImpactTests()
    {
        publication = new(content, store, actor, clock, Options.Create(new Motor365ContentReviewOptions { Enabled = true }));
        people = new(store, actor, scope, clock, publication: publication);
        actor.UserId.Returns(staff);
        store.FindSubjectAsync(patient, Arg.Any<CancellationToken>())
            .Returns(new MotorSubject(patient, Guid.NewGuid(), "Synthetic", "America/Bogota"));
        content.PublishedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<Motor365ParameterDraft>());
        content.PublishedContentAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<Motor365ParameterDraft>());
        content.When(x => x.Add(Arg.Any<Motor365ParameterDraft>())).Do(info => row = info.Arg<Motor365ParameterDraft>());
        content.FindAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(info => row?.Id == info.Arg<Guid>() ? row : null);
        Transactions<MotorDraftView>(true);
        Transactions<(Motor365Person, MotorData, int, Motor365EngineParams?, Motor365EngineParams?, MotorServingCatalogs?,
            int, string, string)>(false);
    }

    [Theory]
    [InlineData(1, 8)]
    [InlineData(362, 365)]
    public async Task Preview_compares_the_real_engine_in_a_bounded_read_only_snapshot(int first, int last)
    {
        LoadPlan(first);
        var draft = await StageAsync();
        var preview = await people.PreviewParameterImpactAsync(patient, draft.Id, default);

        Assert.Equal(draft.Hash, preview.DraftHash);
        Assert.Equal("pending", preview.DraftStatus);
        Assert.True(preview.AppliesDraft);
        Assert.Equal((1, 1, 2), (preview.BaseVersion, preview.CurrentVersion, preview.ProspectiveVersion));
        Assert.Equal(Enumerable.Range(first, last - first + 1), preview.Days.Select(x => x.Day));
        Assert.Equal(2500, preview.Days[0].After.Nutrition.Kcal);
        Assert.NotEqual(preview.Days[0].Before.Nutrition.Kcal, preview.Days[0].After.Nutrition.Kcal);
        await store.Received(1).LoadAsync(patient, false, Arg.Any<CancellationToken>());
        await store.DidNotReceive().LoadAsync(patient, true, Arg.Any<CancellationToken>());
        await scope.Received(1).EnsureAsync(patient, "Program.Profile360View", Arg.Any<CancellationToken>());
        store.DidNotReceive().AddParams(Arg.Any<Motor365EngineParams>());
        store.DidNotReceive().AddAudit(Arg.Any<Motor365AuditLog>());
        await store.DidNotReceive().SaveSnapshotAsync(Arg.Any<Motor365PlanSnapshot>(), Arg.Any<CancellationToken>());
        Assert.Null(row!.PublishedVersion);
    }

    [Fact]
    public async Task Preview_of_tone_shows_the_reference_even_if_legacy_serves_a_newer_revision()
    {
        LoadPlan(1, WellnessGoal.Tone);
        Latest(2, 2300);
        var draft = await StageAsync(version: 2);

        var preview = await people.PreviewParameterImpactAsync(patient, draft.Id, default);
        Assert.False(preview.AppliesDraft);
        Assert.Equal((2, 2, 1), (preview.BaseVersion, preview.CurrentVersion, preview.ProspectiveVersion));
        Assert.NotEqual(preview.Days[0].Before.Nutrition.Kcal, preview.Days[0].After.Nutrition.Kcal);
        Assert.NotEqual(2500, preview.Days[0].After.Nutrition.Kcal);
    }

    [Fact]
    public async Task Preview_rejects_stale_and_terminal_drafts()
    {
        LoadPlan(1);
        var draft = await StageAsync();
        Latest(2, 1500);
        var stale = await Assert.ThrowsAsync<MotorException>(() => people.PreviewParameterImpactAsync(patient, draft.Id, default));
        Assert.Equal("version_conflict", stale.Code);

        row!.PublishedVersion = 2;
        var terminal = await Assert.ThrowsAsync<MotorException>(() => people.PreviewParameterImpactAsync(patient, draft.Id, default));
        Assert.Equal("draft_not_previewable", terminal.Code);
    }

    [Fact]
    public async Task Preview_refuses_personal_app_session_before_loading_the_plan()
    {
        actor.IsApp.Returns(true);
        var forbidden = await Assert.ThrowsAsync<MotorException>(
            () => people.PreviewParameterImpactAsync(patient, Guid.NewGuid(), default));
        Assert.Equal("forbidden", forbidden.Code);
        await store.DidNotReceive().LoadAsync(patient, Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    private void Latest(int version, int femaleFloor) =>
        store.FindParamsAsync(null, Arg.Any<CancellationToken>()).Returns(new Motor365EngineParams
        {
            Version = version,
            ChangedBy = staff, Reason = "Synthetic",
            ParametersJson = JsonSerializer.Serialize(WellnessParameters.Default with { FloorFemale = femaleFloor },
                JsonSerializerOptions.Web),
        });

    private void LoadPlan(int day, WellnessGoal goal = WellnessGoal.LoseWeight)
    {
        var person = new Motor365Person
        {
            PatientId = patient, BirthYear = 1991, ActivityLevel = 2, HeightCm = 165, InitialWeightKg = 75,
            InitialWaistCm = 90, Sex = WellnessSex.Female, Goal = goal, StartDate = new DateOnly(2026, 11, 25).AddDays(1 - day),
        };
        var screening = new Motor365Screening
        {
            PersonId = patient, SubmissionId = Guid.NewGuid(),
            ParQ1 = 0, ParQ2 = 0, ParQ3 = 0, ParQ4 = 0, ParQ5 = 0, ParQ6 = 0, ParQ7 = 0,
            Nqs1 = 0, Nqs2 = 0, Nqs3 = 0, Nqs4 = 0, Nqs5 = 0, Nqs6 = 0,
        };
        var receipts = new MotorReceipts(new(Guid.NewGuid(), "1.0", clock.GetUtcNow()), new(Guid.NewGuid(), "1.0", clock.GetUtcNow()));
        store.LoadAsync(patient, false, Arg.Any<CancellationToken>())
            .Returns(new MotorData(person, screening, false, receipts, []));
    }

    private Task<MotorDraftView> StageAsync(int version = 1) =>
        publication.StageAsync(new(JsonSerializer.SerializeToElement(new { floorF = 2500 }), "Synthetic", version), default);

    private void Transactions<T>(bool write) =>
        store.InTransactionAsync(write, Arg.Any<Func<CancellationToken, Task<T>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<T>>>()(call.Arg<CancellationToken>()));

    private sealed class TestClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 26, 2, 0, 0, TimeSpan.Zero);
    }
}
