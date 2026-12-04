using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Seeders;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CoppAddresd.UnitTests.Auth.Seeders;

/// <summary>
/// El modelo wellness (Admin, coach, content_reviewer, Auditor) se valida en
/// RoleSeederTests. Aquí se conserva la garantía de que el seeder de Admin no
/// pisa una contraseña rotada.
/// </summary>
public sealed class WellbeingRoleMatrixTests
{
    [Fact]
    public async Task Seed_AdminExistente_ConservaLaContrasenaRotada()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection().AddLogging().AddDataProtection().Services;
        services.AddDbContext<AuthDbContext>(o => o.UseSqlite(connection));
        services.AddIdentityCore<ApplicationUser>().AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<AuthDbContext>().AddDefaultTokenProviders();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<ApplicationRole>>();
        await db.Database.EnsureCreatedAsync();

        var settings = new AuthSettings
        {
            AdminEmail = "admin@example.invalid",
            AdminPassword = Guid.NewGuid() + "!aA9"
        };
        await AdminSeeder.SeedAsync(db, users, roles, settings, NullLogger.Instance);
        var admin = await users.FindByEmailAsync(settings.AdminEmail);
        Assert.NotNull(admin);
        var rotatedPassword = Guid.NewGuid() + "!aA9";
        Assert.True((await users.ChangePasswordAsync(admin, settings.AdminPassword, rotatedPassword)).Succeeded);

        await AdminSeeder.SeedAsync(db, users, roles, settings, NullLogger.Instance);

        Assert.True(await users.CheckPasswordAsync(admin, rotatedPassword));
        Assert.False(await users.CheckPasswordAsync(admin, settings.AdminPassword));
        Assert.True(await users.IsInRoleAsync(admin, "Admin"));
    }
}
