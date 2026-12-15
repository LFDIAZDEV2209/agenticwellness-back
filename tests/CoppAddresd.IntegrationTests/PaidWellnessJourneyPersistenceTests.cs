using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoppAddresd.Api.BackgroundJobs;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Api.Context;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Features.LegalDocuments;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Repositories;
using CoppAddresd.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using NSubstitute;

namespace CoppAddresd.IntegrationTests;

public sealed class PaidWellnessJourneyPersistenceTests
{
    internal const string ConnectionVariable = "COP_TEST_DB_CONNECTION";

    [PaidWellnessJourneyPostgresFact]
    public Task Submit_PersistsEveryAnswerForEachGoal_AndRetriesDoNotRewriteTheDraft() =>
        WithDatabaseAsync(async db =>
        {
            var store = new WellnessJourneyStore(db, TimeProvider.System, AcceptedConsents());

            foreach (var goal in new[] { "bajar", "masa", "def" })
            {
                var userId = Guid.NewGuid();
                var (patientId, paymentId) = await SeedAccountAsync(db, userId);
                var controller = JourneyController(store, userId);
                var submissionId = Guid.NewGuid();
                var expected = JsonNode.Parse("""
                    {
                      "name": "QA Onboarding", "goal": "bajar", "sex": "F", "age": 34,
                      "heightCm": 171.5, "weightKg": 70.25, "waistCm": 82.5, "targetWeightKg": 65,
                      "activity": 3, "pace": "m", "vegetarian": true, "dairyFree": false,
                      "parq": [0,1,0,0,0,0,0], "nqs": [1,0,0,0,0,0],
                      "doctorConfirmed": true, "nutritionistConfirmed": true,
                      "terms": {"version": "wellness-v1-2026-11", "acceptedAt": "2026-12-01T10:00:00+00:00"}
                    }
                    """)!.AsObject();
                expected["goal"] = goal;
                expected["targetWeightKg"] = goal == "masa" ? 75 : 65;
                var body = (JsonObject)expected.DeepClone();
                body["name"] = "  QA Onboarding  ";
                body["email"] = "fixture@example.test"; // Account identity is not a questionnaire answer.
                var draft = body.Deserialize<WellnessJourneyDemoController.JourneyDraft>(JsonSerializerOptions.Web)!;
                Assert.IsType<UnprocessableEntityObjectResult>(await controller.Submit(
                    new(submissionId, draft with { Parq = [null, 1, 0, 0, 0, 0, 0] }), default));
                Assert.Empty(await ReadSavedAsync(db, patientId, paymentId));

                Assert.IsType<AcceptedAtActionResult>(await controller.Submit(new(submissionId, draft), default));
                var original = Assert.Single(await ReadSavedAsync(db, patientId, paymentId));
                Assert.Equal(submissionId, original.SubmissionId);
                Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(original.DraftJson)));

                var retry = draft with { Terms = draft.Terms! with { AcceptedAt = DateTimeOffset.UtcNow } };
                Assert.IsType<AcceptedAtActionResult>(await controller.Submit(new(submissionId, retry), default));
                Assert.IsType<ConflictObjectResult>(await controller.Submit(
                    new(Guid.NewGuid(), draft with { DairyFree = !draft.DairyFree }), default));
                Assert.Equal(original, Assert.Single(await ReadSavedAsync(db, patientId, paymentId)));
            }
        });

    [PaidWellnessJourneyPostgresFact]
    public Task Demo_SubmitAndRecoverReady_BothExposeDayOneWithoutReplacingThePlan() =>
        WithDatabaseAsync(async db =>
        {
            var clock = TimeProvider.System;
            var journeys = new WellnessJourneyStore(db, clock, AcceptedConsents());
            var store = new Motor365Store(db);
            var workerPeople = new MotorPeople(store, Substitute.For<IMotor365Actor>(),
                Substitute.For<IPatientScopeGuard>(), clock);
            var activation = new WellnessJourneyMotorActivation(journeys, workerPeople);
            var unrelated = Guid.NewGuid();
            await SeedAccountAsync(db, unrelated);
            var unrelatedJourney = JourneyController(journeys, unrelated);

            foreach (var legacyReady in new[] { false, true })
            {
                var userId = Guid.NewGuid();
                var (patientId, _) = await SeedAccountAsync(db, userId);
                await SeedReceiptsAsync(db, userId);
                var journey = JourneyController(journeys, userId);
                var submissionId = Guid.NewGuid();
                Assert.IsType<AcceptedAtActionResult>(await journey.Submit(new(submissionId, DemoDraft()), default));
                var claim = Assert.IsType<WellnessJourneyClaim>(await journeys.ClaimNextAsync(default));
                Assert.IsType<NotFoundObjectResult>(await unrelatedJourney.GetGeneration(claim.GenerationId, default));
                var output = JsonSerializer.Serialize(WellnessJourneyDemoFixture.Produce(claim.GenerationId, clock.GetUtcNow()),
                    JsonSerializerOptions.Web);
                var plan = PlanController(db, journeys, userId, patientId, clock);
                Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
                    await plan.Get("me", null, default)).StatusCode);

                if (legacyReady)
                {
                    await journeys.FinishAsync(claim, output, null, default);
                    var firstRead = await ReadStatusAsync(journey);
                    Assert.Equal(("pending", 2), firstRead);
                    Assert.Equal(firstRead, await ReadStatusAsync(journey));
                    claim = Assert.IsType<WellnessJourneyClaim>(await journeys.ClaimNextAsync(default));
                    Assert.Equal(2, claim.Attempts);
                }

                Assert.True(await activation.ProvisionAsync(claim, default));
                Assert.True(await activation.ProvisionAsync(claim, default));
                var replacement = new MotorPersonInput(null, Guid.NewGuid(), null, "F", 34, 165, 60, 79, 68, 2,
                    "masa", "m", 0, 0, [0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0, 0, 0],
                    false, false, new(null, null), null, null, null);
                Assert.False((await workerPeople.ProvisionFromJourneyAsync(patientId, userId, replacement, default)).Created);
                await journeys.FinishAsync(claim, output, null, default);
                Assert.False(await activation.ProvisionAsync(claim, default)); // Lease finalizado.
                Assert.Equal(("ready", legacyReady ? 2 : 1), await ReadStatusAsync(journey));
                Assert.Null(await journeys.ClaimNextAsync(default));

                var persisted = await db.Motor365People.AsNoTracking().SingleAsync(person => person.PatientId == patientId);
                Assert.Equal(1, persisted.PlanVersion);
                Assert.Equal(70.25m, persisted.InitialWeightKg);
                Assert.True(persisted.Vegetarian);
                Assert.Single(await db.Motor365Screenings.Where(item => item.PersonId == patientId).ToListAsync());
                Assert.Equal(2, await db.Motor365Consents.CountAsync(item => item.PersonId == patientId));
                var day = Assert.IsType<Motor365DayResponse>(Assert.IsAssignableFrom<IValueHttpResult>(
                    await plan.Get("me", null, default, includeMenu: true)).Value);
                Assert.True(day.Real);
                Assert.Equal(1, day.Today);
                Assert.NotNull(day.Exercise);
                Assert.Equal(4, day.MealPlan!.Meals.Count);
            }
        });

    [PaidWellnessJourneyPostgresFact]
    public Task Demo_WorkerEnforcesAccessAndPreservesProfessionalReview() =>
        WithDatabaseAsync(async db =>
        {
            var clock = TimeProvider.System;
            var journeys = new WellnessJourneyStore(db, clock, AcceptedConsents());
            var activation = new WellnessJourneyMotorActivation(journeys,
                new MotorPeople(new Motor365Store(db), Substitute.For<IMotor365Actor>(),
                    Substitute.For<IPatientScopeGuard>(), clock));

            var expiredOwner = Guid.NewGuid();
            var (_, expiredPayment) = await SeedAccountAsync(db, expiredOwner);
            await SeedReceiptsAsync(db, expiredOwner);
            var expiredJourney = JourneyController(journeys, expiredOwner);
            Assert.IsType<AcceptedAtActionResult>(await expiredJourney.Submit(new(Guid.NewGuid(), DemoDraft()), default));
            var expiredClaim = Assert.IsType<WellnessJourneyClaim>(await journeys.ClaimNextAsync(default));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE auth."PaidActivations" SET "MembershipExpiresAt" = now() - interval '1 day'
                WHERE "PaymentId" = {expiredPayment}
                """);
            var rejected = await Assert.ThrowsAsync<MotorException>(() => activation.ProvisionAsync(expiredClaim, default));
            Assert.Equal("journey_access_changed", rejected.Code);
            await journeys.FinishAsync(expiredClaim, null, rejected.Code, default);
            Assert.Empty(await db.Motor365People.ToListAsync());

            var userId = Guid.NewGuid();
            var (patientId, _) = await SeedAccountAsync(db, userId);
            var journey = JourneyController(journeys, userId);
            var submissionId = Guid.NewGuid();
            var draft = DemoDraft() with { Parq = [1, 0, 0, 0, 0, 0, 0], DoctorConfirmed = true };
            Assert.IsType<AcceptedAtActionResult>(await journey.Submit(new(submissionId, draft), default));
            var claim = Assert.IsType<WellnessJourneyClaim>(await journeys.ClaimNextAsync(default));

            var error = await Assert.ThrowsAsync<MotorException>(() => activation.ProvisionAsync(claim, default));
            Assert.Equal("eligibility_required", error.Code);
            Assert.Empty(await db.Motor365People.ToListAsync());
            await SeedReceiptsAsync(db, userId);
            Assert.True(await activation.ProvisionAsync(claim, default));

            var plan = PlanController(db, journeys, userId, patientId, clock);
            var response = Assert.IsAssignableFrom<IStatusCodeHttpResult>(await plan.Get("me", null, default));
            Assert.Equal(409, response.StatusCode);
        });

    private static Motor365PlanController PlanController(AppDbContext db, WellnessJourneyStore journeys, Guid user,
        Guid patient, TimeProvider clock)
    {
        var scope = Substitute.For<IPatientScopeGuard>();
        scope.EnsureSelfAsync(user, Arg.Any<CancellationToken>()).Returns(patient);
        var patientActor = Substitute.For<IPatientScopeActor>();
        patientActor.UserId.Returns(user);
        var motorActor = Substitute.For<IMotor365Actor>();
        motorActor.UserId.Returns(user);
        motorActor.IsApp.Returns(true);
        var motor = new MotorPeople(new Motor365Store(db), motorActor, scope, clock);
        return new(scope, patientActor, motor, new WellnessPlanGate(db, journeys),
            new MotorWeightProgressReader(motor, new MetricsHistoryRepository(db)))
        {
            ControllerContext = new ControllerContext { HttpContext = AppContextForTest() }
        };
    }

    private static async Task<(string Status, int Attempts)> ReadStatusAsync(WellnessJourneyDemoController controller)
    {
        var body = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await controller.Latest(default)).Value,
            JsonSerializerOptions.Web);
        return (body.GetProperty("status").GetString()!, body.GetProperty("attempts").GetInt32());
    }

    private static WellnessJourneyDemoController.JourneyDraft DemoDraft() =>
        new("bajar", "F", 34, 171.5m, 70.25m, 82.5m, 65, 3, "m", true, false,
            [0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0, 0, 0], false, false,
            new("wellness-v1-2026-11", DateTimeOffset.UtcNow));

    private static async Task SeedReceiptsAsync(AppDbContext db, Guid user)
    {
        foreach (var code in new[] { "paid-demo-terms-es", "paid-demo-privacy-es" })
        {
            var document = Guid.NewGuid();
            var version = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO erp.legal_documents VALUES ({document}, {code}, {version});
                INSERT INTO erp.legal_document_versions VALUES ({version}, {document}, 1, 0, true);
                INSERT INTO app.legal_document_acceptances
                VALUES ({Guid.NewGuid()}, {user}, {version}, {code}, 'es', now(), NULL)
                """);
        }
    }

    private static async Task WithDatabaseAsync(Func<AppDbContext, Task> run)
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable)!)
        {
            Database = "postgres", Pooling = false
        };
        Assert.Contains(connection.Host, new[] { "localhost", "127.0.0.1", "::1" });
        var dbName = "copp_wellness_journey_test_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"""CREATE DATABASE "{dbName}" TEMPLATE template0""", admin))
            await create.ExecuteNonQueryAsync();

        try
        {
            connection.Database = dbName;
            await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseNpgsql(connection.ConnectionString).Options);
            await db.Database.ExecuteSqlRawAsync("""
                CREATE SCHEMA app;
                CREATE SCHEMA auth;
                CREATE SCHEMA erp;
                CREATE TABLE app.patient_profiles (
                    id uuid PRIMARY KEY, user_id uuid NOT NULL, deleted_at timestamptz, status text NOT NULL,
                    first_name text, last_name text, timezone text, date_of_birth date
                );
                CREATE TABLE erp.legal_documents (id uuid PRIMARY KEY, code text, current_version_id uuid);
                CREATE TABLE erp.legal_document_versions (
                    id uuid PRIMARY KEY, document_id uuid, major int, minor int, is_published bool);
                CREATE TABLE app.legal_document_acceptances (
                    id uuid PRIMARY KEY, user_id uuid, legal_document_version_id uuid, scope text, locale text,
                    accepted_at timestamptz, withdrawn_at timestamptz);
                CREATE TABLE erp.professionals (id uuid PRIMARY KEY);
                CREATE TABLE auth."PaidActivations" (
                    "PaymentId" uuid PRIMARY KEY, "LinkedUserId" uuid NOT NULL, "Language" text NOT NULL,
                    "MembershipPaid" boolean NOT NULL, "MembershipState" text NOT NULL,
                    "MembershipExpiresAt" timestamptz, "ConfirmedAt" timestamptz NOT NULL,
                    "Plan" text NOT NULL, "RedeemedAt" timestamptz
                );
                CREATE TABLE public."__EFMigrationsHistory" (
                    "MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL
                );
                """);
            var migrations = db.Database.GetMigrations().ToArray();
            var index = Array.FindIndex(migrations, id => id.EndsWith("_AddWellnessJourneyDemoGeneration", StringComparison.Ordinal));
            Assert.True(index > 0);
            var pauseDays = migrations.Single(id => id.EndsWith("_AddMotor365PauseDays", StringComparison.Ordinal));
            await db.Database.ExecuteSqlRawAsync(db.GetService<IMigrator>().GenerateScript(
                migrations[index - 1], pauseDays, MigrationsSqlGenerationOptions.NoTransactions));
            var paces = Array.FindIndex(migrations, id => id.EndsWith("_AddMotor365PaceChanges", StringComparison.Ordinal));
            await db.Database.ExecuteSqlRawAsync(db.GetService<IMigrator>().GenerateScript(
                migrations[paces - 1], migrations[paces], MigrationsSqlGenerationOptions.NoTransactions));
            await run(db);
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"""DROP DATABASE "{dbName}" WITH (FORCE)""", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static IAccountLegalConsentService AcceptedConsents()
    {
        var consents = Substitute.For<IAccountLegalConsentService>();
        consents.GetJourneyStatusAsync(Arg.Any<Guid>(), "es", Arg.Any<CancellationToken>())
            .Returns(new AccountLegalConsentStatus("es", true, []));
        return consents;
    }

    private static async Task<(Guid PatientId, Guid PaymentId)> SeedAccountAsync(AppDbContext db, Guid userId)
    {
        var patientId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO app.patient_profiles (id, user_id, status, first_name, last_name, timezone)
            VALUES ({patientId}, {userId}, 'Activo', 'Prueba', 'Motor', 'America/Bogota');
            INSERT INTO auth."PaidActivations" VALUES
                ({paymentId}, {userId}, 'es', true, 'active', now() + interval '1 month', now(), 'monthly', now());
            """);
        return (patientId, paymentId);
    }

    private static WellnessJourneyDemoController JourneyController(WellnessJourneyStore store, Guid userId)
    {
        var current = Substitute.For<ICurrentContext>();
        current.UserId.Returns(userId);
        return new(new(true, false, TimeSpan.Zero), store, current)
        {
            ControllerContext = new ControllerContext { HttpContext = AppContextForTest() }
        };
    }

    private static DefaultHttpContext AppContextForTest() => new()
    {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("aud", "app")], "fixture"))
    };

    private static Task<List<SavedDraft>> ReadSavedAsync(AppDbContext db, Guid patientId, Guid paymentId) =>
        db.Database.SqlQuery<SavedDraft>($"""
            SELECT id AS "GenerationId", submission_id AS "SubmissionId", draft_json::text AS "DraftJson"
            FROM app.wellness_journey_generations WHERE patient_id = {patientId} AND payment_id = {paymentId}
            """).ToListAsync();

    private sealed record SavedDraft(Guid GenerationId, Guid SubmissionId, string DraftJson);
}

public sealed class PaidWellnessJourneyPostgresFactAttribute : FactAttribute
{
    public PaidWellnessJourneyPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PaidWellnessJourneyPersistenceTests.ConnectionVariable)))
            Skip = "Requires a disposable local PostgreSQL instance via COP_TEST_DB_CONNECTION.";
    }
}
