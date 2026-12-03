using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Api.Context;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Application.Features.LegalDocuments;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Infrastructure.Persistence;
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
    public async Task Submit_PersistsEveryAnswerForEachGoal_AndRetriesDoNotRewriteTheDraft()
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
                CREATE TABLE app.patient_profiles (
                    id uuid PRIMARY KEY, user_id uuid NOT NULL, deleted_at timestamptz, status text NOT NULL
                );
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
            await db.Database.ExecuteSqlRawAsync(db.GetService<IMigrator>().GenerateScript(migrations[index - 1], migrations[index]));

            var consents = Substitute.For<IAccountLegalConsentService>();
            consents.GetJourneyStatusAsync(Arg.Any<Guid>(), "es", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AccountLegalConsentStatus("es", true, [])));
            var store = new WellnessJourneyStore(db, TimeProvider.System, consents);

            foreach (var goal in new[] { "bajar", "masa", "def" })
            {
                var userId = Guid.NewGuid();
                var patientId = Guid.NewGuid();
                var paymentId = Guid.NewGuid();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO app.patient_profiles VALUES ({patientId}, {userId}, NULL, 'Activo');
                    INSERT INTO auth."PaidActivations" VALUES
                        ({paymentId}, {userId}, 'es', true, 'active', now() + interval '1 month', now(), 'monthly', now());
                    """);
                var current = Substitute.For<ICurrentContext>();
                current.UserId.Returns(userId);
                var controller = new WellnessJourneyDemoController(new(true, false, TimeSpan.Zero), store, current)
                {
                    ControllerContext = new ControllerContext
                    {
                        HttpContext = new DefaultHttpContext
                        {
                            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("aud", "app")], "fixture"))
                        }
                    }
                };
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
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"""DROP DATABASE "{dbName}" WITH (FORCE)""", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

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
