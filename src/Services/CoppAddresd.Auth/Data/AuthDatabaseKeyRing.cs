using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace CoppAddresd.Auth.Data;

internal static class AuthDatabaseKeyRing
{
    internal static async Task InitializeAsync(
        string connectionString, IServiceProvider services, Func<Task> initializeDatabase, CancellationToken ct)
    {
        // El lock de sesión serializa la migración y la creación de la primera clave
        // entre réplicas. La conexión física se cierra aun si falla el inicio.
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        await connection.OpenAsync(ct);
        await AcquireInitializationLockAsync(connection, ct);

        await initializeDatabase();

        // Carga el anillo antes de aceptar tráfico y crea una clave si está vacío.
        var protector = services.GetRequiredService<IDataProtectionProvider>().CreateProtector("Auth.KeyRingStartup");
        _ = protector.Protect("startup");
    }

    private static async Task AcquireInitializationLockAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        // No dejar una consulta en espera con un snapshot abierto. Una migración
        // con CREATE INDEX CONCURRENTLY podría esperar ese mismo snapshot.
        command.CommandText = "SELECT pg_try_advisory_lock(211010, 1)";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            while (await command.ExecuteScalarAsync(deadline.Token) is not true)
                await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("No se obtuvo el bloqueo de inicialización del anillo de claves de Auth.", ex);
        }
    }
}
