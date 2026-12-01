using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using CoppAddresd.Api.Configuration;
using CoppAddresd.Api.Context;
using CoppAddresd.Api.Controllers;
using CoppAddresd.Api.Middleware;
using CoppAddresd.Api.Security;
using CoppAddresd.Application.Features.Patients;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Infrastructure.Persistence;
using CoppAddresd.Infrastructure.Repositories;
using CoppAddresd.Infrastructure.Services;
using MediatR;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using NSubstitute;

namespace CoppAddresd.IntegrationTests;

public sealed partial class NutritionPlanWorkflowTests
{
    [NutritionPostgresFact]
    public async Task Kan155_HttpYPostgresAislanTenantsYAuditanAlActor()
    {
        await using var owner = Context();
        var person = await PatientAsync(owner);
        var other = await PatientAsync(owner);
        var professional = NutritionProfessional(person.Id);
        var tenantA = professional.Employee.Organization;
        var tenantB = new Organization { Id = Guid.NewGuid(), Code = "kan155-b", Name = "B" };
        var clinicA = new Clinic { Id = Guid.NewGuid(), Organization = tenantA, Name = "A" };
        var clinicB = new Clinic { Id = Guid.NewGuid(), Organization = tenantB, Name = "B" };
        owner.Clinics.AddRange(clinicA, clinicB);
        person.Clinic = clinicA;
        other.Clinic = clinicB;
        var coachId = person.UserId!.Value;
        var auditorId = other.UserId!.Value;
        professional.Employee.UserId = coachId;
        owner.Professionals.Add(professional);
        // La asignación contractual cruzada permite demostrar que el filtro de asignaciones por sí solo no basta.
        owner.PatientProfessionalAssignments.AddRange(
            new() { PatientId = person.Id, ProfessionalId = professional.Id },
            new() { PatientId = other.Id, ProfessionalId = professional.Id });
        await owner.SaveChangesAsync();
        owner.Motor365People.AddRange(
            CreateYear365Person(person.Id, new DateOnly(2026, 11, 1)),
            CreateYear365Person(other.Id, new DateOnly(2026, 11, 1)));
        await owner.SaveChangesAsync();

        var role = $"kan155_{Guid.NewGuid():N}";
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var ownerConnection = new NpgsqlConnection(connection);
        await using var lifetime = ownerConnection;
        await ownerConnection.OpenAsync();
        await using (var grant = new NpgsqlCommand($"""
            CREATE ROLE {role} LOGIN INHERIT NOSUPERUSER NOBYPASSRLS PASSWORD '{password}' IN ROLE app_user;
            GRANT SELECT ON ALL TABLES IN SCHEMA app, erp TO {role};
            GRANT UPDATE ON app.patient_profiles TO {role};
            """, ownerConnection))
            await grant.ExecuteNonQueryAsync();

        var limited = new NpgsqlConnectionStringBuilder(connection)
            { Username = role, Password = password, MaxPoolSize = 1 };
        try
        {
            var scoped = Substitute.For<IScopedAuthorizationClient>();
            IReadOnlyList<string> ForUser(Guid user) => user == auditorId
                ? ["Patients.View", "Audit.View", "Patients.Delete"]
                : ["Patients.ViewOwn", "Patients.Update", "Wellness.View", "Wellness.Manage"];
            scoped.GetEffectivePermissionsAsync(Arg.Any<Guid>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyList<ScopeEntry>>(), Arg.Any<CancellationToken>())
                .Returns(call => ForUser(call.ArgAt<Guid>(0)));
            scoped.AuthorizeAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyList<ScopeEntry>>(), Arg.Any<CancellationToken>())
                .Returns(call => ForUser(call.ArgAt<Guid>(0)).Contains(call.ArgAt<string>(2)));
            var assignments = Substitute.For<IAuthScopedAssignmentsClient>();
            assignments.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(
                new ScopedAssignmentsResult([new(Guid.NewGuid(), "Prueba", "Organization", tenantA.Id) { IsActive = true }], []));

            var key = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32));
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            builder.Host.UseDefaultServiceProvider(o => o.ValidateOnBuild = false);
            builder.Services.AddControllers(o => o.Filters.Add<HealthAccessAuditFilter>())
                .AddApplicationPart(typeof(PatientsController).Assembly);
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddSingleton(scoped);
            builder.Services.AddSingleton(assignments);
            builder.Services.AddSingleton(Substitute.For<IEmployeeRepository>());
            builder.Services.AddScoped<ICurrentContext, CurrentContext>();
            builder.Services.AddScoped<IPatientRepository, PatientRepository>();
            builder.Services.AddScoped<HealthTenantContext>();
            builder.Services.AddScoped<IAuditActorContext, HttpAuditActorContext>();
            builder.Services.AddScoped<HealthTenantConnectionInterceptor>();
            builder.Services.AddScoped<AuditTriggerInterceptor>();
            builder.Services.AddDbContext<AppDbContext>((services, options) => options.UseNpgsql(limited.ConnectionString)
                .AddInterceptors(services.GetRequiredService<HealthTenantConnectionInterceptor>(),
                    services.GetRequiredService<AuditTriggerInterceptor>()));
            builder.Services.AddMediatR(options => options.RegisterServicesFromAssemblyContaining<GetPatientQuery>());
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddMotor365Api();
            builder.Services.AddMotor365AuthPermissions();
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
                o.TokenValidationParameters = new()
                {
                    IssuerSigningKey = key, ValidIssuer = "kan155", ValidAudience = "erp",
                });
            await using var app = builder.Build();
            app.UseMiddleware<ExceptionHandlingMiddleware>();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseMiddleware<HealthTenantMiddleware>();
            app.MapControllers();
            await app.StartAsync();

            using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };

            async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, Guid user, string access, Guid tenant)
            {
                var jwt = new JwtSecurityToken("kan155", "erp",
                    [new(JwtRegisteredClaimNames.Sub, user.ToString()), new(ClaimTypes.Role, access)],
                    expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new(key, SecurityAlgorithms.HmacSha256));
                using var request = new HttpRequestMessage(method, path);
                request.Headers.Authorization = new("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));
                request.Headers.Add("X-Organization-Id", tenant.ToString());
                if (method == HttpMethod.Put) request.Content = JsonContent.Create(new { });
                if (method == HttpMethod.Patch) request.Content = JsonContent.Create(new { status = "Inactivo" });
                using var response = await http.SendAsync(request);
                return response.StatusCode;
            }

            var own = $"/api/v1/patients/{person.Id}";
            var foreign = $"/api/v1/patients/{other.Id}";
            Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Get, own, coachId, "coach", tenantA.Id));
            Assert.Equal(HttpStatusCode.NotFound, await SendAsync(HttpMethod.Get, foreign, coachId, "coach", tenantA.Id));
            Assert.Equal(HttpStatusCode.NotFound, await SendAsync(HttpMethod.Get, foreign, coachId, "coach", tenantB.Id));
            Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Put, "/v1/engine/params", coachId, "coach", tenantA.Id));
            Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Get, own, auditorId, "Auditor", tenantA.Id));
            Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(HttpMethod.Delete, own, auditorId, "Auditor", tenantA.Id));
            Assert.Equal(HttpStatusCode.NotFound, await SendAsync(HttpMethod.Patch, $"{foreign}/status", coachId, "coach", tenantA.Id));
            Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Patch, $"{own}/status", coachId, "coach", tenantA.Id));

            await using var raw = new NpgsqlConnection(limited.ConnectionString);
            await raw.OpenAsync();
            await using var check = raw.CreateCommand();
            check.CommandText = """
                SELECT rolsuper OR rolbypassrls FROM pg_roles WHERE rolname = current_user
                """;
            Assert.Equal(false, await check.ExecuteScalarAsync());
            check.CommandText = "SELECT count(*) FROM app.person";
            Assert.Equal(0L, await check.ExecuteScalarAsync()); // El pool no conserva el actor de la última petición.
            check.CommandText = """
                SELECT set_config('copp.health_mode', 'tenant', false),
                       set_config('copp.health_org_id', @tenant, false),
                       set_config('audit.actor_type', 'USER', false),
                       set_config('audit.user_id', @actor, false)
                """;
            check.Parameters.AddWithValue("tenant", tenantA.Id.ToString());
            check.Parameters.AddWithValue("actor", coachId.ToString());
            await check.ExecuteNonQueryAsync();
            check.CommandText = "SELECT patient_id FROM app.person";
            Assert.Equal(person.Id, await check.ExecuteScalarAsync());
            check.CommandText = "SELECT count(*) FROM app.person";
            Assert.Equal(1L, await check.ExecuteScalarAsync());
            check.Parameters.AddWithValue("foreign", other.Id);
            check.CommandText = "UPDATE app.patient_profiles SET notes = 'cruzado' WHERE id = @foreign";
            Assert.Equal(0, await check.ExecuteNonQueryAsync());
            check.Parameters.AddWithValue("person", person.Id);
            check.Parameters.AddWithValue("clinic", clinicB.Id);
            check.CommandText = "UPDATE app.patient_profiles SET clinic_id = @clinic WHERE id = @person";
            var transfer = await Assert.ThrowsAsync<PostgresException>(() => check.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, transfer.SqlState);
            check.CommandText = "UPDATE app.patient_profiles SET notes = 'local' WHERE id = @person";
            Assert.Equal(1, await check.ExecuteNonQueryAsync());
            check.CommandText = "SELECT set_config('copp.health_read_only', 'true', false)";
            await check.ExecuteNonQueryAsync();
            check.CommandText = "UPDATE app.patient_profiles SET notes = 'prohibido' WHERE id = @person";
            Assert.Equal(0, await check.ExecuteNonQueryAsync());

            await using var audit = new NpgsqlCommand("""
                SELECT count(*) FROM audit.activity_logs
                WHERE user_id = @actor AND record_id = @resource AND metadata ->> 'tenant_id' = @tenant
                  AND action IN ('Access', 'UPDATE') AND request_id IS NOT NULL
                """, ownerConnection);
            audit.Parameters.AddWithValue("actor", coachId);
            audit.Parameters.AddWithValue("resource", person.Id.ToString());
            audit.Parameters.AddWithValue("tenant", tenantA.Id.ToString());
            Assert.Equal(2L, await audit.ExecuteScalarAsync());
        }
        finally
        {
            using var pool = new NpgsqlConnection(limited.ConnectionString);
            NpgsqlConnection.ClearPool(pool);
            await using var revoke = new NpgsqlCommand($"DROP OWNED BY {role}; DROP ROLE {role};", ownerConnection);
            await revoke.ExecuteNonQueryAsync();
        }

        var migrator = owner.GetService<IMigrator>();
        await migrator.MigrateAsync("20261130182000_AddMotor365ExercisePauseEvents");
        await using var policy = new NpgsqlCommand(
            "SELECT relrowsecurity FROM pg_class WHERE oid = 'app.patient_profiles'::regclass", ownerConnection);
        Assert.Equal(false, await policy.ExecuteScalarAsync());
        await migrator.MigrateAsync();
        Assert.Equal(true, await policy.ExecuteScalarAsync());
    }
}
