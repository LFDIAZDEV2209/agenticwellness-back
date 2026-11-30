using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using CoppAddresd.Api.Authorization;
using CoppAddresd.Api.Context;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Api.Middleware;
using CoppAddresd.Api.Security;
using CoppAddresd.Application.Features.WellnessAssessments;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Application.Services;
using CoppAddresd.Infrastructure.Repositories;
using CoppAddresd.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace CoppAddresd.IntegrationTests;

public sealed partial class NutritionPlanWorkflowTests
{
    private const string Assessments = "/api/v1/me/wellness-assessments";

    [NutritionPostgresFact]
    public async Task WellnessAssessmentMigrationReseedsAndRollsBackWithoutChangingScreening()
    {
        await using var db = Context();
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, migration => migration.EndsWith("_AddWellnessAssessments", StringComparison.Ordinal));
        Assert.True(index > 0);
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations[migrations[index]], db.Database.ProviderName!);
        var seed = migration.UpOperations.OfType<SqlOperation>().Single(operation =>
            operation.Sql.Contains("INSERT INTO wellness_assessment.catalogs", StringComparison.Ordinal));

        await db.Database.ExecuteSqlRawAsync(seed.Sql);
        await db.Database.ExecuteSqlRawAsync(seed.Sql);
        var store = new WellnessAssessmentStore(db);
        var snapshot = (await store.ReadAsync(Guid.NewGuid(), null, default))!;
        Assert.Equal(new[] { 5, 4, 4, 3, 4, 3, 4 }, snapshot.Batteries.Select(battery =>
            snapshot.Questions.Count(question => question.BatteryId == battery.Id)));
        Assert.Equal(27, snapshot.Questions.Select(question => question.Id).Distinct().Count());
        Assert.All(snapshot.Questions, question =>
        {
            Assert.False(string.IsNullOrWhiteSpace(question.TextEs));
            Assert.False(string.IsNullOrWhiteSpace(question.TextEn));
            Assert.NotEqual(question.TextEs, question.TextEn);
        });

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(migrations[index - 1]);
        Assert.False(await db.Database.SqlQueryRaw<bool>(
            """SELECT to_regnamespace('wellness_assessment') IS NOT NULL AS "Value" """).SingleAsync());
        Assert.True(await db.Database.SqlQueryRaw<bool>(
            """SELECT to_regclass('app.screening') IS NOT NULL AS "Value" """).SingleAsync());
        await migrator.MigrateAsync(migrations[index]);
        Assert.Equal(27, (await store.ReadAsync(Guid.NewGuid(), null, default))!.Questions.Count);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [NutritionPostgresFact]
    public async Task WellnessAssessmentHttpSharesProgressAndKeepsAnswersPrivate()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        var other = await PatientAsync(db);
        var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        await using var app = await StartAssessmentApiAsync(key);
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };

        string Token(Guid userId, string audience = "app") => new JwtSecurityTokenHandler().WriteToken(
            new JwtSecurityToken("assessments-qa", audience, [new(JwtRegisteredClaimNames.Sub, userId.ToString())],
                expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new(key, SecurityAlgorithms.HmacSha256)));

        var patientToken = Token(patient.UserId!.Value);
        var otherToken = Token(other.UserId!.Value);
        async Task<HttpResponseMessage> Send(string path, string? token, object? body = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Put, Assessments + path);
            if (token is not null) request.Headers.Authorization = new("Bearer", token);
            if (body is not null) request.Content = JsonContent.Create(body);
            return await client.SendAsync(request);
        }

        async Task<T> Read<T>(string path, string? token = null)
        {
            using var response = await Send(path, token ?? patientToken);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl?.NoStore);
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }

        async Task Expect(string path, string? token, HttpStatusCode status, object? body = null)
        {
            using var response = await Send(path, token, body);
            Assert.Equal(status, response.StatusCode);
        }

        await Expect("/progress", null, HttpStatusCode.Unauthorized);
        await Expect("/results", Token(patient.UserId.Value, "erp"), HttpStatusCode.Forbidden);
        await Expect("/next?limit=4", patientToken, HttpStatusCode.BadRequest);
        var initial = await Read<AssessmentNext>("/next?language=en&limit=1");
        Assert.Equal(new AssessmentProgress(1, 0, 7, false, true), initial.Progress);
        var first = Assert.Single(initial.Questions);
        Assert.Equal("health-conditions", first.Id);
        Assert.StartsWith("What ", first.Text);
        var initialResults = await Read<AssessmentResults>("/results");
        Assert.Equal(initial.Progress, initialResults.Progress);
        Assert.Equal("pending_screening", initialResults.Batteries[0].Questions[2].Status);

        var write = new AssessmentAnswerInput(1, Guid.NewGuid(), 0, "Ninguna", "ia");
        await Expect($"/answers/{first.Id}", patientToken, HttpStatusCode.OK, write);
        Assert.DoesNotContain((await Read<AssessmentNext>("/next")).Questions, question => question.Id == first.Id);
        Assert.Contains((await Read<AssessmentNext>("/next", otherToken)).Questions, question => question.Id == first.Id);

        await Expect("/pause", patientToken, HttpStatusCode.NoContent, new AssessmentPauseInput(1, true));
        var paused = await Read<AssessmentNext>("/next");
        Assert.True(paused.Progress.Paused);
        Assert.Empty(paused.Questions);
        Assert.Equal(paused.Progress, (await Read<AssessmentResults>("/results")).Progress);
        Assert.Equal(paused.Progress, await Read<AssessmentProgress>("/progress"));
        // Un paciente sin onboarding del motor puede leer, guardar y posponer sus baterías.
        Assert.False(await db.Motor365People.AnyAsync(row => row.PatientId == patient.Id));
        await Expect("/pause", patientToken, HttpStatusCode.NoContent, new AssessmentPauseInput(1, false));
        Assert.Equal("daily-medications", Assert.Single((await Read<AssessmentNext>("/next")).Questions).Id);

        var correction = write with { OperationId = Guid.NewGuid(), ExpectedRevision = 1, Value = "Corregida", Channel = "manual" };
        var competing = correction with { OperationId = Guid.NewGuid(), Value = "Alternativa" };
        var attempts = await Task.WhenAll(Send($"/answers/{first.Id}", patientToken, correction),
            Send($"/answers/{first.Id}", patientToken, competing));
        using var a = attempts[0];
        using var b = attempts[1];
        Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict },
            attempts.Select(response => response.StatusCode).Order());
        await Expect($"/answers/{first.Id}", patientToken, HttpStatusCode.OK, write);
        await Expect($"/answers/{first.Id}", patientToken, HttpStatusCode.Conflict, write with { Value = "Otro" });
        var result = (await Read<AssessmentResults>("/results?language=en")).Batteries[0].Questions[0];
        var winningValue = a.IsSuccessStatusCode ? correction.Value : competing.Value;
        Assert.Equal((winningValue, "manual", 2), (result.Value, result.Channel, result.Revision));
        await Expect("/answers/chest-pain-activity", patientToken, HttpStatusCode.Conflict,
            new AssessmentAnswerInput(1, Guid.NewGuid(), 0, "no", "manual"));
    }

    [NutritionPostgresFact]
    public async Task WellnessAssessmentPendingAndPausedDoesNotBlockAnEligiblePlan()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        var user = patient.UserId!.Value;
        db.Motor365People.Add(CreateYear365Person(patient.Id, new DateOnly(2026, 11, 1)));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE auth."PaidActivations" (
                "PaymentId" uuid, "LinkedUserId" uuid, "Language" text, "MembershipPaid" boolean,
                "MembershipState" text, "MembershipExpiresAt" timestamptz,
                "ConfirmedAt" timestamptz, "RedeemedAt" timestamptz, "Plan" text
            )
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO auth."PaidActivations" VALUES (
                {Guid.NewGuid()}, {user}, 'es', true, 'active', now() + interval '1 year', now(), now(), 'annual'
            )
            """);
        var consents = Substitute.For<IAccountLegalConsentService>();
        consents.GetJourneyStatusAsync(user, "es", Arg.Any<CancellationToken>())
            .Returns(new Application.Features.LegalDocuments.AccountLegalConsentStatus("es", true, []));
        var gate = new WellnessPlanGate(db, new WellnessJourneyStore(db, TimeProvider.System, consents));
        var store = new WellnessAssessmentStore(db);

        Assert.Empty((await store.ReadAsync(patient.Id, 1, default))!.Answers);
        Assert.Null(await gate.CheckAsync(patient.Id, default));
        Assert.True(await store.SetPauseAsync(patient.Id, new(1, true), default));
        Assert.True((await store.ReadAsync(patient.Id, 1, default))!.Paused);
        Assert.Null(await gate.CheckAsync(patient.Id, default));
    }

    [NutritionPostgresFact]
    public async Task WellnessAssessmentUsesCanonicalScreeningAndCompletesSevenBatteries()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        db.Motor365People.Add(CreateYear365Person(patient.Id, new DateOnly(2026, 11, 1)));
        await db.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow;
        db.Motor365Screenings.Add(new()
        {
            PersonId = patient.Id, SubmissionId = Guid.NewGuid(), RecordedAt = now, ParQ2 = 0, ParQ5 = 1, Nqs1 = 1
        });
        var latest = Guid.NewGuid();
        db.Motor365Screenings.Add(new()
        {
            PersonId = patient.Id, SubmissionId = latest, RecordedAt = now.AddSeconds(1), ParQ2 = 1, ParQ5 = 0, Nqs1 = 0
        });
        await db.SaveChangesAsync();

        var scope = Substitute.For<IPatientScopeGuard>();
        var user = patient.UserId!.Value;
        scope.EnsureSelfAsync(user, Arg.Any<CancellationToken>()).Returns(patient.Id);
        var store = new WellnessAssessmentStore(db);
        var handler = new WellnessAssessmentHandler(scope, store, TimeProvider.System);
        var result = await handler.Handle(new GetAssessmentResults(user, "es", null), default);
        var mapped = result.Batteries[0].Questions.Where(question => question.Source is not null).ToArray();
        Assert.Equal(new[] { "parq-chest-activity", "parq-bones", "nqs-pregnancy" }, mapped.Select(q => q.Source!.QuestionId));
        Assert.Equal(new[] { "yes", "no", "no" }, mapped.Select(q => q.Value));
        Assert.All(mapped, question => Assert.Equal(latest, question.Source!.SubmissionId));

        var asked = new HashSet<string>(StringComparer.Ordinal);
        for (var iteration = 0; iteration < 27; iteration++)
        {
            var next = await handler.Handle(new GetAssessmentNext(user, "es", 3), default);
            if (next.Questions.Count == 0) break;
            Assert.InRange(next.Questions.Count, 1, 3);
            foreach (var question in next.Questions)
            {
                Assert.True(asked.Add(question.Id));
                var write = new AssessmentAnswerInput(1, Guid.NewGuid(), 0, question.Kind == "yes_no" ? "yes" : "Prueba", "manual");
                Assert.Equal(1, await handler.Handle(new PutAssessmentAnswer(user, question.Id, write), default));
            }
        }
        Assert.Equal(24, asked.Count);
        Assert.DoesNotContain(mapped, question => asked.Contains(question.Question.Id));
        var complete = await handler.Handle(new GetAssessmentProgress(user), default);
        Assert.Equal(new AssessmentProgress(1, 7, 7, false, false), complete);
        var finalResult = await handler.Handle(new GetAssessmentResults(user, "en", null), default);
        Assert.Equal(complete, finalResult.Progress);
        Assert.Equal(27, finalResult.Batteries.Sum(battery => battery.Questions.Count));
        Assert.Empty((await handler.Handle(new GetAssessmentNext(user, "en", 3), default)).Questions);
        Assert.Equal(24, (await store.ReadAsync(patient.Id, 1, default))!.Answers.Count);
        Assert.Equal(2, await db.Motor365Screenings.CountAsync(screening => screening.PersonId == patient.Id));
    }

    private async Task<WebApplication> StartAssessmentApiAsync(SymmetricSecurityKey key)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Host.UseDefaultServiceProvider(options => options.ValidateOnBuild = false);
        builder.Services.AddControllers().AddApplicationPart(typeof(MyWellnessAssessmentsController).Assembly);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ICurrentContext, CurrentContext>();
        builder.Services.AddSingleton(Substitute.For<IScopedAuthorizationClient>());
        builder.Services.AddScoped<IPatientScopeActor, PatientScopeActor>();
        builder.Services.AddScoped<IPatientScopeStore, PatientScopeStore>();
        builder.Services.AddScoped<IPatientScopeGuard, PatientScopeGuard>();
        builder.Services.AddScoped<IWellnessAssessmentStore, WellnessAssessmentStore>();
        builder.Services.AddScoped(_ => Context());
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddMediatR(options => options.RegisterServicesFromAssemblyContaining<WellnessAssessmentHandler>());
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new()
            {
                IssuerSigningKey = key, ValidIssuer = "assessments-qa", ValidAudiences = ["app", "erp"]
            };
        });
        builder.Services.AddSingleton<IAuthorizationHandler, AudienceAuthorizationHandler>();
        builder.Services.AddAuthorizationBuilder().AddPolicy(MyWellnessAssessmentsController.PatientPolicy,
            policy => policy.RequireAuthenticatedUser().AddRequirements(new AudienceRequirement("app")));

        var app = builder.Build();
        app.UseMiddleware<ExceptionHandlingMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }
}
