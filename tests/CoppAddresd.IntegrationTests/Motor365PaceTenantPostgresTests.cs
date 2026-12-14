using System.Security.Cryptography;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Wellness365;
using Npgsql;

namespace CoppAddresd.IntegrationTests;

public sealed partial class NutritionPlanWorkflowTests
{
    [NutritionPostgresFact]
    public async Task El_historial_de_ritmo_se_aisla_por_organizacion_y_solo_admite_altas_auditadas()
    {
        await using var owner = Context();
        var person = await PatientAsync(owner);
        var other = await PatientAsync(owner);
        var organizationA = new Organization { Id = Guid.NewGuid(), Code = "pace-a", Name = "A" };
        var organizationB = new Organization { Id = Guid.NewGuid(), Code = "pace-b", Name = "B" };
        var clinicA = new Clinic { Id = Guid.NewGuid(), Organization = organizationA, Name = "A" };
        var clinicB = new Clinic { Id = Guid.NewGuid(), Organization = organizationB, Name = "B" };
        owner.Clinics.AddRange(clinicA, clinicB);
        person.Clinic = clinicA;
        other.Clinic = clinicB;
        await owner.SaveChangesAsync();
        owner.Motor365People.AddRange(
            CreateYear365Person(person.Id, new DateOnly(2026, 11, 1)),
            CreateYear365Person(other.Id, new DateOnly(2026, 11, 1)));
        await owner.SaveChangesAsync();
        owner.Motor365PaceChanges.AddRange(Change(person.Id), Change(other.Id));
        await owner.SaveChangesAsync();

        var role = $"pace_{Guid.NewGuid():N}";
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        // Sin permisos propios sobre el historial: los hereda de app_user, que es lo que se comprueba.
        await ExecuteAsync(connection, $"""
            CREATE ROLE {role} LOGIN INHERIT NOSUPERUSER NOBYPASSRLS PASSWORD '{password}' IN ROLE app_user;
            GRANT SELECT ON app.patient_profiles, erp.clinics TO {role};
            """);
        var limited = new NpgsqlConnectionStringBuilder(connection) { Username = role, Password = password, Pooling = false };
        try
        {
            await using var session = new NpgsqlConnection(limited.ConnectionString);
            await session.OpenAsync();
            var actor = Guid.NewGuid();
            await using (var scope = new NpgsqlCommand($"""
                SELECT set_config('copp.health_mode', 'tenant', false),
                       set_config('copp.health_org_id', '{organizationA.Id}', false),
                       set_config('audit.user_id', '{actor}', false);
                """, session))
                await scope.ExecuteNonQueryAsync();

            await using (var read = new NpgsqlCommand("SELECT person_id FROM app.engine_pace_change", session))
            await using (var rows = await read.ExecuteReaderAsync())
            {
                Assert.True(await rows.ReadAsync());
                Assert.Equal(person.Id, rows.GetGuid(0));
                Assert.False(await rows.ReadAsync());
            }

            Assert.Equal(1, await InsertAsync(session, person.Id));
            var foreign = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(session, other.Id));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, foreign.SqlState);
            foreach (var sql in new[] { "UPDATE app.engine_pace_change SET next_kcal = 1", "DELETE FROM app.engine_pace_change" })
            {
                var denied = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(session, sql));
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            }

            await ExecuteAsync(session, "SELECT set_config('copp.health_read_only', 'true', false)");
            var readOnly = await Assert.ThrowsAsync<PostgresException>(() => InsertAsync(session, person.Id));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, readOnly.SqlState);

            await using var audit = new NpgsqlCommand("""
                SELECT count(*) FROM audit.activity_logs
                WHERE table_name = 'engine_pace_change' AND action = 'INSERT'
                  AND user_id = @actor AND metadata ->> 'tenant_id' = @tenant
                """, new NpgsqlConnection(connection));
            await using var auditConnection = audit.Connection!;
            await auditConnection.OpenAsync();
            audit.Parameters.AddWithValue("actor", actor);
            audit.Parameters.AddWithValue("tenant", organizationA.Id.ToString());
            Assert.Equal(1L, await audit.ExecuteScalarAsync());
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP OWNED BY {role}; DROP ROLE {role};");
        }

        static Motor365PaceChange Change(Guid personId) => new()
        {
            Id = Guid.NewGuid(), PersonId = personId, FromDay = 30, Goal = WellnessGoal.LoseWeight,
            FromPace = WellnessPace.Slow, ToPace = WellnessPace.Moderate, PreviousKcal = 1700, NextKcal = 1550,
            PlanVersion = 2, ChangedAt = DateTimeOffset.UtcNow,
        };

        static async Task<int> InsertAsync(NpgsqlConnection session, Guid personId)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO app.engine_pace_change (id, person_id, from_day, goal, from_pace, to_pace,
                    previous_kcal, next_kcal, plan_version, changed_at)
                VALUES (gen_random_uuid(), @person, 45, 'LoseWeight', 'Moderate', 'Maximum', 1550, 1450, 3, now())
                """, session);
            insert.Parameters.AddWithValue("person", personId);
            return await insert.ExecuteNonQueryAsync();
        }

        static async Task ExecuteAsync(object target, string sql)
        {
            if (target is NpgsqlConnection open)
            {
                await using var command = new NpgsqlCommand(sql, open);
                await command.ExecuteNonQueryAsync();
                return;
            }
            await using var own = new NpgsqlConnection((string)target);
            await own.OpenAsync();
            await ExecuteAsync(own, sql);
        }
    }
}
