using CoppAddresd.Auth.Entities;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.Auth.Data;

public class AuthDbContext : IdentityDbContext<ApplicationUser, ApplicationRole, Guid>, IDataProtectionKeyContext
{
    public AuthDbContext(DbContextOptions<AuthDbContext> options)
        : base(options) { }

    public DbSet<Permission> Permissions => Set<Permission>();
    public DbSet<RolePermission> RolePermissions => Set<RolePermission>();
    public DbSet<UserPermission> UserPermissions => Set<UserPermission>();
    public DbSet<ApplicationUserRole> ApplicationUserRole => Set<ApplicationUserRole>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Application> Applications => Set<Application>();
    public DbSet<UserApplication> UserApplications => Set<UserApplication>();
    public DbSet<ErpAccessOperation> ErpAccessOperations => Set<ErpAccessOperation>();
    public DbSet<ScopedRoleAssignment> ScopedRoleAssignments => Set<ScopedRoleAssignment>();
    public DbSet<ScopedPermissionAssignment> ScopedPermissionAssignments =>
        Set<ScopedPermissionAssignment>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<WelcomeEmailDelivery> WelcomeEmailDeliveries => Set<WelcomeEmailDelivery>();
    public DbSet<OtpCode> OtpCodes => Set<OtpCode>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<AccountDeletionHandoff> AccountDeletionHandoffs => Set<AccountDeletionHandoff>();
    public DbSet<AccountDeletionSession> AccountDeletionSessions => Set<AccountDeletionSession>();
    public DbSet<PaidActivation> PaidActivations => Set<PaidActivation>();

    public DbSet<PaidCheckoutOrder> PaidCheckoutOrders => Set<PaidCheckoutOrder>();
    public DbSet<PaymentWebhookEvent> PaymentWebhookEvents => Set<PaymentWebhookEvent>();
    public DbSet<PaidMembershipDemoEvent> PaidMembershipDemoEvents => Set<PaidMembershipDemoEvent>();
    public DbSet<PaidActivationEmailAttempt> PaidActivationEmailAttempts => Set<PaidActivationEmailAttempt>();

    public DbSet<PrivacyExportArtifact> PrivacyExportArtifacts => Set<PrivacyExportArtifact>();
    public DbSet<PrivacyDispositionEvidence> PrivacyDispositionEvidence => Set<PrivacyDispositionEvidence>();
    public DbSet<PrivacyDeletionCase> PrivacyDeletionCases => Set<PrivacyDeletionCase>();
    public DbSet<PrivacyRequest> PrivacyRequests => Set<PrivacyRequest>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<DataProtectionKey>().ToTable("DataProtectionKeys", "auth");

        var isPostgres = Database.IsNpgsql();
        if (isPostgres)
            builder.HasSequence<long>("PaidActivationSupportReference", "auth").StartsAt(100000);

        builder.Entity<PaidActivation>(b =>
        {
            b.ToTable("PaidActivations", "auth");
            b.HasKey(x => x.PaymentId);
            b.Property(x => x.MembershipState).HasMaxLength(8).HasDefaultValue("active");
            b.Property(x => x.MembershipPaid).HasDefaultValue(true);
            b.Property(x => x.MembershipRevision).HasDefaultValue(0);
            b.Property(x => x.PaymentId).ValueGeneratedNever();
            b.Property(x => x.SupportReference).HasMaxLength(32)
                .HasDefaultValueSql(isPostgres
                    ? """'AW-' || nextval('auth."PaidActivationSupportReference"'::regclass)::text"""
                    // Las pruebas de Identity usan SQLite, que no soporta secuencias.
                    : "'AW-' || (abs(random() % 999999999999) + 100000)");
            b.HasIndex(x => x.SupportReference).IsUnique();
            b.Property(x => x.MemberName).HasMaxLength(120);
            b.Property(x => x.Email).HasMaxLength(254).IsRequired();
            b.Property(x => x.Plan).HasMaxLength(7).IsRequired();
            b.Property(x => x.Language).HasMaxLength(2).IsRequired();
            b.HasIndex(x => x.NextEmailAttemptAt).HasFilter("\"NextEmailAttemptAt\" IS NOT NULL");
            b.Ignore(x => x.IsSimulated);
            b.Property(x => x.Provider).HasMaxLength(16).HasDefaultValue(PaidActivation.SimulatedProvider);
            b.Property(x => x.ProviderPaymentId).HasMaxLength(64);
            b.Property(x => x.ProviderMembershipId).HasMaxLength(64);
            b.Property(x => x.ProviderRefundedPaymentId).HasMaxLength(64);
            b.HasIndex(x => x.ProviderPaymentId).IsUnique();
            b.HasIndex(x => x.ProviderMembershipId).IsUnique();
            b.HasOne(x => x.LinkedUser).WithMany()
                .HasForeignKey(x => x.LinkedUserId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<PaidCheckoutOrder>(b =>
        {
            b.ToTable("PaidCheckoutOrders", "auth");
            b.HasKey(x => x.OrderId);
            b.Property(x => x.OrderId).ValueGeneratedNever();
            b.Property(x => x.Provider).HasMaxLength(16).IsRequired();
            b.Property(x => x.Email).HasMaxLength(254).IsRequired();
            b.Property(x => x.MemberName).HasMaxLength(120);
            b.Property(x => x.Plan).HasMaxLength(7).IsRequired();
            b.Property(x => x.Language).HasMaxLength(2).IsRequired();
            b.Property(x => x.CheckoutConfigurationId).HasMaxLength(64);
            b.Property(x => x.ProviderPaymentId).HasMaxLength(64);
            b.Property(x => x.Status).HasMaxLength(8).IsRequired();
            b.Property(x => x.ReviewReason).HasMaxLength(16);
            b.HasIndex(x => x.CreatedAt).HasFilter("\"Status\" = 'pending'");
        });

        builder.Entity<PaymentWebhookEvent>(b =>
        {
            b.ToTable("PaymentWebhookEvents", "auth");
            b.HasKey(x => x.WebhookId);
            b.Property(x => x.WebhookId).HasMaxLength(128);
            b.Property(x => x.Type).HasMaxLength(64).IsRequired();
            b.Property(x => x.ResourceId).HasMaxLength(64).IsRequired();
            b.Property(x => x.Outcome).HasMaxLength(16);
            b.HasIndex(x => x.NextAttemptAt).HasFilter("\"NextAttemptAt\" IS NOT NULL");
        });

        builder.Entity<PaidMembershipDemoEvent>(b =>
        {
            b.ToTable("PaidMembershipDemoEvents", "auth");
            b.HasKey(x => new { x.PaymentId, x.EventId });
            b.HasIndex(x => new { x.PaymentId, x.Revision }).IsUnique();
            b.Property(x => x.Kind).HasMaxLength(8).IsRequired();
            b.HasOne<PaidActivation>().WithMany().HasForeignKey(x => x.PaymentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PaidActivationEmailAttempt>(b =>
        {
            b.ToTable("PaidActivationEmailAttempts", "auth");
            b.HasKey(x => new { x.PaymentId, x.EmailRevision, x.Attempt });
            b.Property(x => x.Outcome).HasMaxLength(8).IsRequired();
            b.HasOne<PaidActivation>().WithMany().HasForeignKey(x => x.PaymentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PrivacyExportArtifact>(b =>
        {
            b.ToTable("PrivacyExportArtifacts", "auth");
            b.HasKey(x => x.RequestId);
            b.HasOne<PrivacyRequest>().WithOne().HasForeignKey<PrivacyExportArtifact>(x => x.RequestId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(x => x.ExpiresAt).HasFilter("\"ProtectedContent\" IS NOT NULL");
        });
        builder.Entity<PrivacyDispositionEvidence>(b =>
        {
            b.ToTable("PrivacyDispositionEvidence", "auth");
            b.HasKey(x => x.Id);
            b.HasOne<PrivacyDeletionCase>().WithMany().HasForeignKey(x => x.RequestId)
                .OnDelete(DeleteBehavior.Restrict);
            b.Property(x => x.SourceKey).HasMaxLength(64).IsRequired();
            b.Property(x => x.Outcome).HasMaxLength(16).IsRequired();
            b.Property(x => x.EvidenceReference).HasMaxLength(128).IsRequired();
            b.Property(x => x.ActionReference).HasMaxLength(128);
            b.Property(x => x.PolicyReference).HasMaxLength(128);
            b.Property(x => x.ArchiveReference).HasMaxLength(128);
            b.Property(x => x.RestoreReference).HasMaxLength(128);
            b.HasIndex(x => new { x.RequestId, x.SourceKey, x.EvidenceReference }).IsUnique();
            b.HasIndex(x => new { x.RequestId, x.SourceKey, x.RecordedAt });
        });
        builder.Entity<PrivacyDeletionCase>(b =>
        {
            b.ToTable("PrivacyDeletionCases", "auth");
            b.HasKey(x => x.RequestId);
            b.HasOne<PrivacyRequest>().WithOne(x => x.DeletionCase)
                .HasForeignKey<PrivacyDeletionCase>(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
            b.Property(x => x.IdentityEvidence).HasMaxLength(128).IsRequired();
            b.Property(x => x.PolicyReference).HasMaxLength(128).IsRequired();
            b.Property(x => x.PreferencesErasureEvidence).HasMaxLength(128);
            b.Property(x => x.InventoryReference).HasMaxLength(128);
            b.Property(x => x.RestoreReference).HasMaxLength(128);
        });
        builder.Entity<PrivacyRequest>(b =>
        {
            b.ToTable("PrivacyRequests", "auth", t => t.HasCheckConstraint(
                "ck_privacy_request_kind_format",
                """
                ("Kind" = 'export' AND "Format" IS NOT NULL AND "Format" IN ('json', 'csv'))
                    OR ("Kind" = 'deletion' AND "Format" IS NULL)
                """));
            b.HasKey(x => x.Id);
            b.Property(x => x.Kind).HasMaxLength(16).IsRequired();
            b.Property(x => x.Format).HasMaxLength(4);
            // No FK en cascada: la baja de la cuenta no elimina el comprobante.
            b.HasIndex(x => new { x.UserId, x.Kind }).IsUnique().HasFilter("\"ClosedAt\" IS NULL");
        });

        builder.Entity<WelcomeEmailDelivery>(b =>
        {
            b.ToTable("WelcomeEmailDeliveries", "auth", t => t.HasCheckConstraint(
                "ck_welcome_delivery_subject",
                """
                ("UserId" IS NOT NULL AND "PatientId" IS NULL)
                    OR ("UserId" IS NULL AND "PatientId" IS NOT NULL AND "InvitationId" IS NULL)
                """));
            b.HasIndex(x => x.PatientId).IsUnique().HasFilter("\"PatientId\" IS NOT NULL");
            b.HasKey(x => x.Id);
            b.Property(x => x.DeduplicationKey).HasMaxLength(100).IsRequired();
            b.Property(x => x.Status).HasMaxLength(16).IsRequired();
            b.Property(x => x.LastErrorCode).HasMaxLength(64);
            b.HasIndex(x => x.DeduplicationKey).IsUnique();
            b.HasIndex(x => new { x.Status, x.NextAttemptAt });
            b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Invitation>().WithMany().HasForeignKey(x => x.InvitationId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<UserApplication>().Property(x => x.IsSuspended).HasDefaultValue(false);
        builder.Entity<UserApplication>().Property(x => x.SessionVersion).HasDefaultValue(0L).IsConcurrencyToken();
        builder.Entity<RefreshToken>().Property(x => x.ApplicationSessionVersion).HasDefaultValue(0L);
        builder.Entity<ErpAccessOperation>(b =>
        {
            b.ToTable("ErpAccessOperations", "auth");
            b.HasKey(x => x.Id);
            b.Property(x => x.Status).HasMaxLength(16).IsRequired();
            b.HasIndex(x => x.UserId).IsUnique().HasFilter("\"CompletedAt\" IS NULL");
            b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ApplicationUser>(b =>
        {
            b.ToTable("Users", "auth");
            b.Property(u => u.FirstName).HasMaxLength(100).IsRequired();
            b.Property(u => u.LastName).HasMaxLength(100).IsRequired();
            b.HasIndex(u => u.NormalizedEmail)
                .HasDatabaseName("UX_Users_NormalizedEmail")
                .IsUnique()
                .HasFilter("\"NormalizedEmail\" IS NOT NULL");
            b.HasIndex(u => u.PurgeAfter).HasFilter("\"PurgeAfter\" IS NOT NULL AND \"PurgedAt\" IS NULL");
        });

        builder.Entity<ApplicationRole>(b =>
        {
            b.ToTable("Roles", "auth");
            b.Property(r => r.Name).HasMaxLength(100).IsRequired();
            b.Property(r => r.Description).HasMaxLength(500);
            b.Property(r => r.IsSystem).HasDefaultValue(false);
        });

        builder.Entity<IdentityUserClaim<Guid>>(b =>
        {
            b.ToTable("UserClaims", "auth");
        });

        builder.Entity<IdentityUserRole<Guid>>(b =>
        {
            b.ToTable("UserRoles", "auth");
        });

        builder.Entity<IdentityUserLogin<Guid>>(b =>
        {
            b.ToTable("UserLogins", "auth");
        });

        builder.Entity<IdentityUserToken<Guid>>(b =>
        {
            b.ToTable("UserTokens", "auth");
        });

        builder.Entity<IdentityRoleClaim<Guid>>(b =>
        {
            b.ToTable("RoleClaims", "auth");
        });

        builder.Entity<ApplicationUserRole>(b =>
        {
            b.ToTable("UserRoleAssignments", "auth");
            b.HasKey(ur => new { ur.UserId, ur.RoleId });

            b.HasOne(ur => ur.User)
                .WithMany(u => u.UserRoles)
                .HasForeignKey(ur => ur.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(ur => ur.Role)
                .WithMany(r => r.UserRoles)
                .HasForeignKey(ur => ur.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Permission>(b =>
        {
            b.ToTable("Permissions", "auth");
            b.HasKey(p => p.Id);
            b.Property(p => p.Code).HasMaxLength(100).IsRequired();
            b.Property(p => p.Name).HasMaxLength(200).IsRequired();
            b.Property(p => p.Description).HasMaxLength(500);
            b.Property(p => p.Module).HasMaxLength(100).IsRequired();
            b.HasIndex(p => p.Code).IsUnique();
            b.HasIndex(p => p.Module);
        });

        builder.Entity<RolePermission>(b =>
        {
            b.ToTable("RolePermissions", "auth");
            b.HasKey(rp => new { rp.RoleId, rp.PermissionId });

            b.HasOne(rp => rp.Role)
                .WithMany(r => r.RolePermissions)
                .HasForeignKey(rp => rp.RoleId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(rp => rp.Permission)
                .WithMany(p => p.RolePermissions)
                .HasForeignKey(rp => rp.PermissionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<UserPermission>(b =>
        {
            b.ToTable("UserPermissions", "auth");
            b.HasKey(up => new { up.UserId, up.PermissionId });

            b.HasOne(up => up.User)
                .WithMany(u => u.UserPermissions)
                .HasForeignKey(up => up.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(up => up.Permission)
                .WithMany(p => p.UserPermissions)
                .HasForeignKey(up => up.PermissionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<RefreshToken>(b =>
        {
            b.ToTable("RefreshTokens", "auth");
            b.HasKey(rt => rt.Id);
            b.Property(rt => rt.Token).HasMaxLength(256).IsRequired();
            b.HasIndex(rt => rt.Token).IsUnique();
            b.HasIndex(rt => rt.UserId);

            b.HasOne(rt => rt.User)
                .WithMany()
                .HasForeignKey(rt => rt.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(rt => rt.ReplacedByToken)
                .WithMany()
                .HasForeignKey(rt => rt.ReplacedByTokenId)
                .OnDelete(DeleteBehavior.SetNull);

            b.HasOne(rt => rt.Application)
                .WithMany()
                .HasForeignKey(rt => rt.ApplicationId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<Application>(b =>
        {
            b.ToTable("Applications", "auth");
            b.HasKey(a => a.Id);
            b.Property(a => a.Code).HasMaxLength(50).IsRequired();
            b.Property(a => a.Name).HasMaxLength(100).IsRequired();
            b.Property(a => a.Description).HasMaxLength(500);
            b.Property(a => a.IsActive).IsRequired();
            b.HasIndex(a => a.Code).IsUnique();
        });

        builder.Entity<UserApplication>(b =>
        {
            b.ToTable("UserApplications", "auth");
            b.HasKey(ua => new { ua.UserId, ua.ApplicationId });

            b.HasOne(ua => ua.User)
                .WithMany(u => u.UserApplications)
                .HasForeignKey(ua => ua.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(ua => ua.Application)
                .WithMany(a => a.UserApplications)
                .HasForeignKey(ua => ua.ApplicationId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ScopedRoleAssignment>(b =>
        {
            b.ToTable("ScopedRoleAssignments", "auth");
            b.HasKey(s => s.Id);
            b.Property(s => s.ScopeType).HasMaxLength(20).IsRequired();
            b.HasIndex(s => s.UserId);

            b.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(s => s.Role)
                .WithMany()
                .HasForeignKey(s => s.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ScopedPermissionAssignment>(b =>
        {
            b.ToTable("ScopedPermissionAssignments", "auth");
            b.HasKey(s => s.Id);
            b.Property(s => s.ScopeType).HasMaxLength(20).IsRequired();
            b.Property(s => s.Effect).HasMaxLength(10).IsRequired();
            b.HasIndex(s => s.UserId);
            b.HasIndex(s => new
                {
                    s.UserId,
                    s.ScopeType,
                    s.ScopeId,
                    s.PermissionId,
                })
                .HasDatabaseName("ix_scoped_permission_assignments_scope_lookup");

            b.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne(s => s.Permission)
                .WithMany()
                .HasForeignKey(s => s.PermissionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Invitation>(b =>
        {
            b.ToTable("Invitations", "auth");
            b.HasKey(i => i.Id);
            b.Property(i => i.TokenHash).HasMaxLength(64).IsRequired();
            b.Property(i => i.ExpiresAt).IsRequired();
            b.HasIndex(i => i.TokenHash).IsUnique();
            b.HasIndex(i => i.UserId);

            b.HasOne(i => i.User)
                .WithMany()
                .HasForeignKey(i => i.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<AccountDeletionHandoff>(b =>
        {
            b.ToTable("AccountDeletionHandoffs", "auth");
            b.HasKey(h => h.Id);
            b.Property(h => h.CodeHash).HasMaxLength(64).IsRequired();
            b.HasIndex(h => h.CodeHash).IsUnique();
            b.HasIndex(h => h.ExpiresAt);
            b.HasOne<ApplicationUser>().WithMany().HasForeignKey(h => h.UserId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Application>().WithMany().HasForeignKey(h => h.ApplicationId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<AccountDeletionSession>(b =>
        {
            b.ToTable("AccountDeletionSessions", "auth");
            b.HasKey(s => s.Id);
            b.Property(s => s.SecretHash).HasMaxLength(64).IsRequired();
            b.HasIndex(s => s.SecretHash).IsUnique();
            b.HasIndex(s => s.ExpiresAt);
            b.HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<Application>().WithMany().HasForeignKey(s => s.ApplicationId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<OtpCode>(b =>
        {
            b.ToTable("OtpCodes", "auth");
            b.HasKey(o => o.Id);
            b.Property(o => o.DocumentNumber).HasMaxLength(50).IsRequired();
            b.Property(o => o.Channel).HasMaxLength(20).IsRequired();
            b.Property(o => o.Target).HasMaxLength(320).IsRequired();
            b.Property(o => o.CodeHash).HasMaxLength(128).IsRequired();
            b.Property(o => o.Salt).HasMaxLength(128).IsRequired();
            b.HasIndex(o => o.DocumentNumber);
        });

        builder.Entity<UserPreference>(b =>
        {
            b.ToTable("UserPreferences", "auth");
            b.HasKey(u => u.UserId);
            b.Property(u => u.Lang).HasMaxLength(2);
            b.Property(u => u.AccentColor).HasMaxLength(16);
            b.Property(u => u.AvatarConfiguration).HasColumnType("jsonb");
            b.HasOne(u => u.User)
                .WithMany()
                .HasForeignKey(u => u.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
