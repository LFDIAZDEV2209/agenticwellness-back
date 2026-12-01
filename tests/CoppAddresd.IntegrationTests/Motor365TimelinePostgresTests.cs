using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Api.Constants;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Api.Middleware;
using CoppAddresd.Application.Features.Motor365;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Application.Services;
using CoppAddresd.Domain.Wellness365;
using CoppAddresd.Infrastructure.Repositories;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using NSubstitute;

namespace CoppAddresd.IntegrationTests;

public sealed partial class NutritionPlanWorkflowTests
{
    [NutritionPostgresFact]
    public async Task Motor365TimelineHttpUsesLatestStoredDecisionAndAuditsScopedExport()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        var foreign = await PatientAsync(db);
        var noProgram = await PatientAsync(db);
        var professional = NutritionProfessional(patient.Id);
        db.Professionals.Add(professional);
        db.PatientProfessionalAssignments.AddRange(
            new() { PatientId = patient.Id, ProfessionalId = professional.Id },
            new() { PatientId = noProgram.Id, ProfessionalId = professional.Id });
        var start = new DateOnly(2026, 11, 1);
        db.Motor365People.AddRange(CreateYear365Person(patient.Id, start), CreateYear365Person(foreign.Id, start));
        db.Set<Motor365DailyLog>().Add(new()
        {
            PersonId = patient.Id, Day = 14, LogDate = start.AddDays(13), Adherence = 0.75m,
            SleepHours = 8, Energy = 3, Pain = 0, CompletedExercise = false, Symptoms = ["fatiga"],
        });
        for (var version = 1; version <= 2; version++)
            db.Motor365EngineParams.Add(new() { Version = version, ParametersJson = "{}", ChangedBy = patient.UserId!.Value, Reason = "Fixture" });
        Motor365EngineEvent Item(Guid owner, int day, int version, int parameters, string kind, int date, string text) => new()
        {
            Id = Guid.NewGuid(), PersonId = owner, Day = day, PlanVersion = version, ParamsVersion = parameters,
            Kind = kind, MessageEs = text, MessageEn = $"EN {text}", OccurredAt = new DateTimeOffset(2026, 11, date, 0, 0, 0, TimeSpan.Zero),
        };
        var stale = Item(patient.Id, 14, 1, 1, "sin", 13, "Decisión anterior");
        var adjustment = Item(patient.Id, 14, 2, 2, "ajuste", 14, "=texto \"seguro\"");
        var phase = Item(patient.Id, 14, 1, 1, "modo", 14, "Cambio de fase");
        var other = Item(foreign.Id, 14, 1, 1, "meta", 14, "NO_VISIBLE");
        db.Motor365EngineEvents.AddRange(stale, adjustment, phase, other);
        await db.SaveChangesAsync();

        var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
        var user = Guid.NewGuid();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Host.UseDefaultServiceProvider(o => o.ValidateOnBuild = false);
        builder.Services.AddControllers().AddApplicationPart(typeof(Year365ReportController).Assembly);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<IPatientScopeActor, UsageHttpActor>();
        builder.Services.AddScoped<IPatientScopeStore, PatientScopeStore>();
        builder.Services.AddScoped<IPatientScopeGuard, PatientScopeGuard>();
        builder.Services.AddScoped(_ => new CoppAddresd.Infrastructure.Persistence.AppDbContext(
            new DbContextOptionsBuilder<CoppAddresd.Infrastructure.Persistence.AppDbContext>()
                .UseNpgsql(connection, cfg => cfg.EnableRetryOnFailure()).Options));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddMotor365Api();
        var exerciseDayReader = Substitute.For<IStaffExerciseDayReader>();
        exerciseDayReader.ReadAsync(patient.Id, Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var requested = call.ArgAt<int?>(1) ?? 14;
            return Task.FromResult<StaffExerciseDay?>(new(requested, 14, start.AddDays(requested - 1), 1,
                requested == 14 ? new(20, [new("walk", 20, new("Caminata", "Walk"))]) : null,
                requested == 14 ? new(false, 0.75m, ["fatiga"]) : null));
        });
        builder.Services.AddSingleton(exerciseDayReader);
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
        {
            o.MapInboundClaims = false;
            o.TokenValidationParameters = new()
            {
                IssuerSigningKey = key, ValidIssuer = "timeline-qa", ValidAudiences = ["app", "erp"], RoleClaimType = "role",
            };
        });
        await using var app = builder.Build();
        app.UseMiddleware<ExceptionHandlingMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };

        string Token(string audience = "erp", bool view = true, bool export = false,
            bool follow = false, bool manage = false, bool admin = false, bool sessions = false, bool editSessions = false)
        {
            var claims = new List<Claim> { new("sub", user.ToString()), new("professional_id", professional.Id.ToString()) };
            if (view) claims.Add(new("permission", PermissionCodes.ProgramProfile360View));
            if (export) claims.Add(new("permission", PermissionCodes.ProgramExport));
            if (follow) claims.Add(new("permission", MotorFollowUpAccess.View));
            if (manage) claims.Add(new("permission", MotorFollowUpAccess.Manage));
            if (admin) claims.Add(new("role", "Admin"));
            if (sessions) claims.Add(new("permission", "Program.ExerciseSessionView"));
            if (editSessions) claims.Add(new("permission", "Program.ExerciseSessionManage"));
            return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("timeline-qa", audience,
                claims, expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new(key, SecurityAlgorithms.HmacSha256)));
        }

        async Task<HttpResponseMessage> Send(Guid id, string? token, string query = "", bool export = false)
        {
            using var request = new HttpRequestMessage(export ? HttpMethod.Post : HttpMethod.Get,
                $"/api/v1/program/erp/patients/{id}/motor-timeline{(export ? "/export" : "")}{query}");
            if (token is not null) request.Headers.Authorization = new("Bearer", token);
            return await http.SendAsync(request);
        }

        using (var result = await Send(patient.Id, null)) Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        using (var result = await Send(patient.Id, Token("app", export: true))) Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var result = await Send(patient.Id, Token(view: false))) Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var result = await Send(foreign.Id, Token())) Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        using (var result = await Send(patient.Id, Token(), "?from=2026-11-15&to=2026-11-14")) Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        using (var result = await Send(patient.Id, Token(), "?kind=unknown")) Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        using (var result = await Send(noProgram.Id, Token()))
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Empty(json.GetProperty("events").EnumerateArray());
        }
        using (var result = await Send(patient.Id, Token()))
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.True(result.Headers.CacheControl?.NoStore);
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            var ids = json.GetProperty("events").EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).ToArray();
            Assert.Equal(new[] { adjustment.Id, phase.Id }, ids);
        }
        using (var result = await Send(patient.Id, Token(), "?from=2026-11-13&to=2026-11-13&kind=sin"))
        {
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Empty(json.GetProperty("events").EnumerateArray());
        }
        using (var result = await Send(patient.Id, Token("app", export: true), export: true)) Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var result = await Send(patient.Id, Token(), export: true)) Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var result = await Send(patient.Id, Token(view: false, export: true), export: true)) Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var result = await Send(foreign.Id, Token(export: true), export: true)) Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        using (var result = await Send(noProgram.Id, Token(export: true), export: true)) Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        using (var result = await Send(patient.Id, Token(export: true), "?lang=fr", export: true)) Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Empty(await db.Motor365AuditLog.AsNoTracking().Where(x => x.PersonId == patient.Id).ToArrayAsync());

        using var csv = await Send(patient.Id, Token(export: true), "?from=2026-11-14&to=2026-11-14&kind=ajuste&lang=es", export: true);
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        Assert.Equal("text/csv", csv.Content.Headers.ContentType?.MediaType);
        var content = await csv.Content.ReadAsStringAsync();
        Assert.Contains(adjustment.Id.ToString(), content);
        Assert.Contains("\"'=texto \"\"seguro\"\"\"", content);
        Assert.DoesNotContain(phase.Id.ToString(), content);
        Assert.DoesNotContain(patient.Id.ToString(), content);
        Assert.DoesNotContain("NO_VISIBLE", content);
        var audit = Assert.Single(await db.Motor365AuditLog.AsNoTracking().Where(x => x.PersonId == patient.Id).ToArrayAsync());
        Assert.Equal(user, audit.ActorUserId);
        Assert.Equal("timeline.export", audit.Action);
        Assert.Equal(4, await db.Motor365EngineEvents.CountAsync());

        // El contenido privado no se mezcla con la app, la bitácora exportable ni la auditoría.
        var followUpKey = Guid.NewGuid();
        const string note = "Seguimiento interno sintético.";
        async Task<HttpResponseMessage> FollowUp(Guid patientId, string token, string? text = null)
        {
            using var request = new HttpRequestMessage(text is null ? HttpMethod.Get : HttpMethod.Post,
                $"/api/v1/program/erp/patients/{patientId}/motor-timeline/follow-ups");
            request.Headers.Authorization = new("Bearer", token);
            if (text is not null)
            {
                request.Headers.Add("Idempotency-Key", followUpKey.ToString());
                request.Content = JsonContent.Create(new { kind = "note", text });
            }
            return await http.SendAsync(request);
        }
        using (var result = await FollowUp(patient.Id, Token("app", follow: true, manage: true)))
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var result = await FollowUp(patient.Id, Token(admin: true, export: true)))
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var result = await FollowUp(patient.Id, Token(follow: true), note))
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var result = await FollowUp(foreign.Id, Token(follow: true, manage: true, admin: true), note))
            Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        var writer = Token(follow: true, manage: true);
        using (var result = await FollowUp(patient.Id, writer, note))
        {
            Assert.Equal(HttpStatusCode.Created, result.StatusCode);
            Assert.NotNull(result.Headers.Location);
            Assert.True(result.Headers.CacheControl?.NoStore);
        }
        using (var result = await FollowUp(patient.Id, writer, note))
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        using (var result = await FollowUp(patient.Id, writer, "Otro texto para la misma solicitud."))
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        using (var result = await FollowUp(patient.Id, Token(follow: true)))
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(note, Assert.Single(json.GetProperty("items").EnumerateArray()).GetProperty("text").GetString());
        }
        using (var result = await Send(patient.Id, Token(export: true), export: true))
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.DoesNotContain(note, await result.Content.ReadAsStringAsync());
        }
        var followUpAudit = Assert.Single(await db.Motor365AuditLog.AsNoTracking()
            .Where(x => x.PersonId == patient.Id && x.Action == "timeline.follow-up.create").ToArrayAsync());
        Assert.Equal(user, followUpAudit.ActorUserId);

        async Task<HttpResponseMessage> Session(Guid person, string token, string path = "", object? body = null, Guid? requestId = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post,
                $"/api/v1/program/erp/patients/{person}/motor-timeline/sessions{path}");
            request.Headers.Authorization = new("Bearer", token);
            if (body is not null)
            {
                request.Headers.Add("Idempotency-Key", (requestId ?? Guid.NewGuid()).ToString());
                request.Content = JsonContent.Create(body);
            }
            return await http.SendAsync(request);
        }

        using (var result = await Session(patient.Id, Token(sessions: true)))
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var data = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Empty(data.GetProperty("items").EnumerateArray());
        }
        using (var result = await Session(foreign.Id, Token(sessions: true, admin: true)))
            Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        using (var result = await Session(patient.Id, Token("app", sessions: true, editSessions: true)))
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var result = await Session(patient.Id, Token(follow: true, manage: true)))
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);

        var exerciseWriter = Token(sessions: true, editSessions: true);
        var exerciseReader = Token(sessions: true);
        using (var result = await Session(patient.Id, exerciseReader, "/day?day=14"))
        {
            var payload = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            Assert.Equal("2026-11-14", payload.GetProperty("localDate").GetString());
            Assert.False(payload.GetProperty("appLog").GetProperty("completedExercise").GetBoolean());
            Assert.Equal("walk", payload.GetProperty("exercise").GetProperty("items")[0].GetProperty("id").GetString());
        }
        var recordedSet = new StaffExerciseInput(["walk"], 17, [], 1, 0, null);
        using (var result = await Session(patient.Id, exerciseReader, "/14", recordedSet))
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var result = await Session(patient.Id, exerciseWriter, "/15", recordedSet))
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        using (var result = await Session(patient.Id, exerciseWriter, "/14", recordedSet with { ExerciseIds = ["unassigned"] }))
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        using (var result = await Session(patient.Id, exerciseWriter, "/14", recordedSet with { PlanVersion = 2 }))
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);

        var sessionRequest = Guid.NewGuid();
        using (var result = await Session(patient.Id, exerciseWriter, "/14", recordedSet, sessionRequest))
            Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        using (var result = await Session(patient.Id, exerciseWriter, "/14", recordedSet, sessionRequest))
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        using (var result = await Session(patient.Id, exerciseWriter, "/14", recordedSet))
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        var corrected = recordedSet with { ExpectedRevision = 1, DurationMinutes = 18, Reason = "Minuto omitido", Symptoms = ["fatiga"] };
        using (var result = await Session(patient.Id, exerciseWriter, "/14", corrected))
            Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        using (var result = await Session(patient.Id, exerciseWriter, "/14", corrected))
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        using (var result = await Session(patient.Id, exerciseReader, "/day?day=14"))
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var payload = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(18, payload.GetProperty("session").GetProperty("durationMinutes").GetInt32());
            Assert.Equal(new[] { 2, 1 }, payload.GetProperty("history").EnumerateArray().Select(x => x.GetProperty("revision").GetInt32()).ToArray());
        }
        using (var result = await Session(patient.Id, exerciseReader, $"?from={DateTime.UtcNow:yyyy-MM-dd}"))
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var payload = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Single(payload.GetProperty("items").EnumerateArray());
        }
        var appClose = await db.Set<Motor365DailyLog>().AsNoTracking().SingleAsync(x => x.PersonId == patient.Id && x.Day == 14);
        Assert.False(appClose.CompletedExercise);
        Assert.Equal(0.75m, appClose.Adherence);
        Assert.Equal(new[] { "fatiga" }, appClose.Symptoms);
        Assert.Equal(2, await db.Motor365AuditLog.AsNoTracking().CountAsync(
            x => x.PersonId == patient.Id && x.Action.StartsWith("timeline.exercise-session.")));
        Assert.Equal(4, await db.Motor365EngineEvents.CountAsync());

        db.Motor365EngineEvents.AddRange(Enumerable.Range(31, 43)
            .Select(day => Item(patient.Id, day, 2, 2, "modo", 14, "Decisión paginada")));
        await db.SaveChangesAsync();
        using (var result = await Send(patient.Id, Token(), "?page=1"))
        {
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(json.GetProperty("hasNext").GetBoolean());
            Assert.Equal(40, json.GetProperty("events").GetArrayLength());
        }
        using (var result = await Send(patient.Id, Token(), "?page=2"))
        {
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(json.GetProperty("hasNext").GetBoolean());
            Assert.Equal(5, json.GetProperty("events").GetArrayLength());
        }

        var motor = new Motor365Store(db);
        var parameters = await db.Motor365EngineParams.SingleAsync(x => x.Version == 2);
        Motor365PauseDay Decision(int day, int version, bool safety, bool scheduled = false) => new()
        {
            PersonId = patient.Id, Day = day, Date = start.AddDays(day - 1), PlanVersion = version,
            SafetyExercise = safety, Scheduled = scheduled,
        };
        var occurredAt = new DateTimeOffset(2026, 11, 22, 13, 44, 0, TimeSpan.Zero);
        await motor.InTransactionAsync(true, async ct =>
        {
            await motor.SavePauseDaysAsync(patient.Id, [Decision(20, 3, false, scheduled: true),
                Decision(21, 3, true, scheduled: true), Decision(22, 3, true)], parameters, occurredAt, ct);
            return true;
        }, default);
        await motor.InTransactionAsync(true, async ct =>
        {
            await motor.SavePauseDaysAsync(patient.Id, [Decision(23, 4, false, scheduled: true)],
                parameters, occurredAt.AddDays(1), ct);
            // No hay un día previo observado que acredite esta transición.
            await motor.SavePauseDaysAsync(patient.Id, [Decision(26, 4, true)],
                parameters, occurredAt.AddDays(1), ct);
            return true;
        }, default);

        using (var result = await Send(patient.Id, Token(), "?kind=pausa_ej&from=2026-11-22&to=2026-11-22"))
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            var pause = Assert.Single(json.GetProperty("events").EnumerateArray());
            Assert.Equal(21, pause.GetProperty("day").GetInt32());
            Assert.Equal(3, pause.GetProperty("planVersion").GetInt32());
            Assert.Equal(2, pause.GetProperty("parametersVersion").GetInt32());
            Assert.Equal(occurredAt, pause.GetProperty("occurredAt").GetDateTimeOffset());
        }
        using (var result = await Send(patient.Id, Token(export: true), "?kind=reanudar_ej&lang=en", export: true))
        {
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var record = await result.Content.ReadAsStringAsync();
            Assert.Contains("end of the safety-related exercise pause", record);
            Assert.Contains("This does not indicate that a session is available.", record);
        }

        // Una corrección reemplaza la vista efectiva, pero conserva la evidencia anterior.
        await motor.InTransactionAsync(true, async ct =>
        {
            await motor.SavePauseDaysAsync(patient.Id, [Decision(21, 5, false, scheduled: true),
                Decision(22, 5, false), Decision(23, 5, false, scheduled: true)],
                parameters, occurredAt.AddDays(2), ct);
            return true;
        }, default);
        foreach (var kind in new[] { "pausa_ej", "reanudar_ej" })
        {
            using var result = await Send(patient.Id, Token(), $"?kind={kind}");
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            var json = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Empty(json.GetProperty("events").EnumerateArray());
            Assert.Equal(1, await db.Motor365EngineEvents.CountAsync(e => e.PersonId == patient.Id && e.Kind == kind));
        }

        if (Environment.GetEnvironmentVariable("COP_KAN151_ERP_DIR") is { Length: > 0 } erp)
        {
            var tool = new ProcessStartInfo("node")
            {
                WorkingDirectory = Path.GetFullPath(erp), UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var argument in new[] { "node_modules/@playwright/test/cli.js", "test", "--config",
                         "playwright.motor-timeline.config.ts", "--grep", "@real-session" })
                tool.ArgumentList.Add(argument);
            tool.Environment["COP_KAN151_SESSIONS_API"] = http.BaseAddress!.GetLeftPart(UriPartial.Authority);
            tool.Environment["COP_KAN151_SESSIONS_PATIENT"] = patient.Id.ToString();
            tool.Environment["COP_KAN151_SESSIONS_TOKEN"] = exerciseWriter;
            using var browser = Process.Start(tool) ?? throw new InvalidOperationException("Playwright no pudo iniciar.");
            var output = browser.StandardOutput.ReadToEndAsync();
            var errors = browser.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try { await browser.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                if (!browser.HasExited) browser.Kill(entireProcessTree: true);
                throw;
            }
            Assert.True(browser.ExitCode == 0, await output + "\n" + await errors);
            var persisted = await db.Set<MotorStaffExerciseSession>().AsNoTracking()
                .SingleAsync(row => row.PersonId == patient.Id && row.Day == 14 && row.Revision == 3);
            Assert.Equal(19, persisted.DurationMinutes);
        }
    }

    [NutritionPostgresFact]
    public async Task Motor365ClosuresRecordOnlyEffectiveExercisePauses()
    {
        await using var db = Context();
        var patient = await PatientAsync(db);
        var start = new DateOnly(2026, 11, 1);
        db.Motor365People.Add(CreateYear365Person(patient.Id, start));
        await db.SaveChangesAsync();
        await SeedYear365MotorConsentAsync(db, patient);

        var actor = Substitute.For<IMotor365Actor>();
        var owner = patient.UserId!.Value;
        actor.UserId.Returns(owner);
        actor.IsApp.Returns(true);
        var scope = Substitute.For<IPatientScopeGuard>();
        scope.EnsureSelfAsync(owner, Arg.Any<CancellationToken>()).Returns(patient.Id);
        var clock = new Year365TestClock();
        var people = new MotorPeople(new Motor365Store(db), actor, scope, clock);
        var timeline = new MotorTimelineStore(db);

        async Task<int> Close(int day, int pain = 0)
        {
            clock.UtcNow = new DateTimeOffset(start.AddDays(day - 1).ToDateTime(new(15, 0)), TimeSpan.Zero);
            return (await people.CloseDayAsync(new(patient.Id, day, new(.8m, 8, 3, pain, [], null, null, 0)), default)).Ver;
        }

        await Close(1, pain: 8);
        Assert.Empty(await timeline.ReadForExportAsync(patient.Id, new(null, null, "pausa_ej"), default));
        var pauseVersion = await Close(2);
        Assert.Equal(pauseVersion, await Close(2));
        await Close(3);
        Assert.Empty(await timeline.ReadForExportAsync(patient.Id, new(null, null, "reanudar_ej"), default));
        var resumeVersion = await Close(4);

        var pausedDay = await people.ReadStaffExerciseDayAsync(patient.Id, 2, default);
        Assert.Null(pausedDay.Exercise);
        Assert.Equal(start.AddDays(1), pausedDay.LocalDate);
        var resumedDay = await people.ReadStaffExerciseDayAsync(patient.Id, 4, default);
        Assert.Equal(4, resumedDay.Today);
        Assert.NotNull(resumedDay.Exercise);
        Assert.False(resumedDay.AppLog!.CompletedExercise);

        var paused = Assert.Single(await timeline.ReadForExportAsync(patient.Id, new(null, null, "pausa_ej"), default));
        Assert.Equal((2, pauseVersion, 1), (paused.Day, paused.PlanVersion, paused.ParametersVersion));
        Assert.Equal(start.AddDays(1), DateOnly.FromDateTime(paused.OccurredAt.UtcDateTime));
        var resumed = Assert.Single(await timeline.ReadForExportAsync(patient.Id, new(null, null, "reanudar_ej"), default));
        Assert.Equal((4, resumeVersion, 1), (resumed.Day, resumed.PlanVersion, resumed.ParametersVersion));
        Assert.Equal(2, await db.Motor365EngineEvents.CountAsync(e => e.PersonId == patient.Id &&
            (e.Kind == "pausa_ej" || e.Kind == "reanudar_ej")));
    }
}
