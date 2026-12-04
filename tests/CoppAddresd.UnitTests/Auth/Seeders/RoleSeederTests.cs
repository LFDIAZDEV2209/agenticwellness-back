using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Seeders;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace CoppAddresd.UnitTests.Auth.Seeders;

/// <summary>
/// Modelo wellness de una sola plataforma: Admin, coach, content_reviewer y
/// Auditor. Los roles clínicos/legado se eliminan, sus holders se convierten a
/// coach/Auditor/Admin y las asignaciones con clínica desaparecen.
/// </summary>
public class RoleSeederTests
{
    private sealed class Harness : IDisposable
    {
        private readonly SqliteConnection _connection;

        public Harness()
        {
            _connection = new SqliteConnection("DataSource=:memory:");
            _connection.Open();
            var options = new DbContextOptionsBuilder<AuthDbContext>()
                .UseSqlite(_connection)
                .Options;
            Db = new AuthDbContext(options);
            Db.Database.EnsureCreated();
        }

        public AuthDbContext Db { get; }

        public void Dispose()
        {
            Db.Dispose();
            _connection.Dispose();
        }
    }

    private static async Task SeedAsync(Harness h)
    {
        await PermissionSeeder.SeedAsync(h.Db, NullLogger.Instance);
        await RoleSeeder.SeedAsync(h.Db, NullLogger.Instance);
    }

    private static async Task<IReadOnlyList<string>> PermissionsOf(Harness h, string roleName) =>
        await h.Db.Roles.AsNoTracking()
            .Where(r => r.Name == roleName)
            .SelectMany(r => r.RolePermissions.Select(rp => rp.Permission.Code))
            .ToListAsync();

    private static async Task<ApplicationUser> UserAsync(Harness h, string email)
    {
        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            FirstName = "QA",
            LastName = "Role",
            IsActive = true,
            EmailConfirmed = true,
        };
        h.Db.Users.Add(user);
        await h.Db.SaveChangesAsync();
        return user;
    }

    [Fact]
    public async Task Seed_DejaSoloLosRolesWellness()
    {
        using var h = new Harness();
        await SeedAsync(h);

        var names = await h.Db.Roles.AsNoTracking().Select(r => r.Name).ToListAsync();
        Assert.Contains("coach", names);
        Assert.Contains("content_reviewer", names);
        Assert.Contains("Auditor", names);
        foreach (var legacy in new[]
        {
            "clinical_admin", "OrganizationAdmin", "ClinicAdmin", "ClinicalDirector",
            "Professional", "NutritionReviewer", "Nurse", "Receptionist",
            "CareCoordinator", "Finance", "Physician", "Nutritionist",
            "Psychologist", "Coordinator",
        })
            Assert.DoesNotContain(legacy, names);
    }

    [Fact]
    public async Task Seed_ConvierteHoldersGlobalesYScoped()
    {
        using var h = new Harness();
        await PermissionSeeder.SeedAsync(h.Db, NullLogger.Instance);

        var adminLegacy = new ApplicationRole { Name = "clinical_admin", NormalizedName = "CLINICAL_ADMIN", IsActive = true, IsSystem = true };
        var professionalLegacy = new ApplicationRole { Name = "Professional", NormalizedName = "PROFESSIONAL", IsActive = true, IsSystem = true };
        var nurseLegacy = new ApplicationRole { Name = "Nurse", NormalizedName = "NURSE", IsActive = true, IsSystem = true };
        var financeLegacy = new ApplicationRole { Name = "Finance", NormalizedName = "FINANCE", IsActive = true, IsSystem = true };
        h.Db.Roles.AddRange(adminLegacy, professionalLegacy, nurseLegacy, financeLegacy);
        await h.Db.SaveChangesAsync();

        var adminUser = await UserAsync(h, "legacy.admin@test.invalid");
        var professionalUser = await UserAsync(h, "legacy.professional@test.invalid");
        var nurseUser = await UserAsync(h, "legacy.nurse@test.invalid");
        var financeUser = await UserAsync(h, "legacy.finance@test.invalid");

        h.Db.UserRoles.AddRange(
            new IdentityUserRole<Guid> { UserId = adminUser.Id, RoleId = adminLegacy.Id },
            new IdentityUserRole<Guid> { UserId = professionalUser.Id, RoleId = professionalLegacy.Id },
            new IdentityUserRole<Guid> { UserId = nurseUser.Id, RoleId = nurseLegacy.Id },
            new IdentityUserRole<Guid> { UserId = financeUser.Id, RoleId = financeLegacy.Id });
        h.Db.ScopedRoleAssignments.Add(new ScopedRoleAssignment
        {
            UserId = professionalUser.Id,
            RoleId = professionalLegacy.Id,
            ScopeType = "Clinic",
            ScopeId = Guid.NewGuid(),
        });
        await h.Db.SaveChangesAsync();

        await RoleSeeder.SeedAsync(h.Db, NullLogger.Instance);

        var names = await h.Db.Roles.AsNoTracking().Select(r => r.Name).ToListAsync();
        Assert.DoesNotContain("clinical_admin", names);
        Assert.DoesNotContain("Professional", names);
        Assert.DoesNotContain("Nurse", names);
        Assert.DoesNotContain("Finance", names);

        async Task HasRole(ApplicationUser user, string role)
        {
            var roleId = await h.Db.Roles.Where(r => r.Name == role).Select(r => r.Id).SingleAsync();
            Assert.True(await h.Db.UserRoles.AnyAsync(ur => ur.UserId == user.Id && ur.RoleId == roleId));
        }

        await HasRole(adminUser, "Admin");
        await HasRole(professionalUser, "coach");
        await HasRole(nurseUser, "coach");
        await HasRole(financeUser, "Auditor");
        Assert.Empty(h.Db.ScopedRoleAssignments);
    }

    [Theory]
    [InlineData("coach", "Wellness.Manage", "Wellness.Parameters.Publish", "Wellness.Content.Approve")]
    [InlineData("content_reviewer", "Wellness.Content.Approve", "Wellness.Parameters.Publish", "Wellness.Manage")]
    [InlineData("Auditor", "Patients.View", "Patients.Create", "Wellness.Parameters.Publish")]
    public async Task Seed_MatrizDeBienestar(string role, string allowed, string denied1, string denied2)
    {
        using var h = new Harness();
        await SeedAsync(h);
        var codes = await PermissionsOf(h, role);
        Assert.Contains(allowed, codes);
        Assert.DoesNotContain(denied1, codes);
        Assert.DoesNotContain(denied2, codes);
    }

    [Fact]
    public async Task Seed_LimpiezaEsIdempotente()
    {
        using var h = new Harness();
        await SeedAsync(h);
        var roles = await h.Db.Roles.CountAsync();
        var permissions = await h.Db.RolePermissions.CountAsync();
        await SeedAsync(h);
        Assert.Equal(roles, await h.Db.Roles.CountAsync());
        Assert.Equal(permissions, await h.Db.RolePermissions.CountAsync());
    }

    [Fact]
    public async Task Seed_MarcaRolesWellnessComoIsSystem()
    {
        using var h = new Harness();
        await SeedAsync(h);
        var systemRoles = await h.Db.Roles.AsNoTracking()
            .Where(r => r.IsSystem)
            .Select(r => r.Name)
            .ToListAsync();
        Assert.Contains("coach", systemRoles);
        Assert.Contains("content_reviewer", systemRoles);
        Assert.Contains("Auditor", systemRoles);
        Assert.DoesNotContain("Professional", systemRoles);
        Assert.DoesNotContain("clinical_admin", systemRoles);
    }
}
