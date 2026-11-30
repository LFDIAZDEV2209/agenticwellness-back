using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace CoppAddresd.IntegrationTests;

public sealed class AuditAppendOnlyPostgresTests
{
    [AuditPostgresFact]
    public async Task ActivityLogs_AppUserPuedeInsertarYLeerPeroNoModificarNiPurgar()
    {
        var settings = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION"));
        if (settings.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new InvalidOperationException("La prueba de auditoría exige PostgreSQL local.");

        settings.Database = "postgres";
        settings.Pooling = false;
        var database = $"audit_acl_test_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(settings.ConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, $"CREATE DATABASE {database}");
        try
        {
            settings.Database = database;
            await using var connection = new NpgsqlConnection(settings.ConnectionString);
            await connection.OpenAsync();
            await using var db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);

            var migration = db.Database.GetMigrations().Single(id =>
                id.EndsWith("_InitialAuditSchema", StringComparison.Ordinal));
            await ExecuteAsync(connection, db.GetService<IMigrator>().GenerateScript(toMigration: migration));

            await ExecuteAsync(connection, "SET ROLE app_user");
            await using var role = new NpgsqlCommand("""
                SELECT NOT r.rolsuper AND NOT r.rolbypassrls AND c.relowner <> r.oid
                FROM pg_roles r CROSS JOIN pg_class c
                WHERE r.rolname = current_user AND c.oid = 'audit.activity_logs'::regclass
                """, connection);
            Assert.Equal(true, await role.ExecuteScalarAsync());

            await ExecuteAsync(connection, """
                INSERT INTO audit.activity_logs (action, schema_name, table_name, record_id, actor_type)
                VALUES ('INSERT', 'app', 'audit_test', 'synthetic', 'SYSTEM')
                """);
            foreach (var mutation in new[]
            {
                "UPDATE audit.activity_logs SET record_id = 'changed' WHERE record_id = 'synthetic'",
                "DELETE FROM audit.activity_logs WHERE record_id = 'synthetic'",
                "TRUNCATE audit.activity_logs"
            })
            {
                var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, mutation));
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
            }

            await using var remaining = new NpgsqlCommand(
                "SELECT record_id FROM audit.activity_logs", connection);
            Assert.Equal("synthetic", await remaining.ExecuteScalarAsync());
        }
        finally
        {
            await ExecuteAsync(admin, $"DROP DATABASE {database}");
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
