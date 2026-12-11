using System.Globalization;
using System.Security.Claims;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Data;
using CoppAddresd.Auth.Entities;
using CoppAddresd.Auth.Interfaces;
using CoppAddresd.Auth.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;
using AuthApplication = CoppAddresd.Auth.Entities.Application;

namespace CoppAddresd.IntegrationTests;

public sealed class PaidLinkedEmailVerificationTests : IAsyncLifetime
{
    private const string Email = "membership-confirmation@example.test";
    private const string Password = "SyntheticPaid1!";
    private readonly string database = "copp_paid_verify_test_" + Guid.NewGuid().ToString("N");
    private readonly Guid payment = Guid.NewGuid();
    private string admin = "";
    private bool created;
    private ServiceProvider services = null!;

    public async Task InitializeAsync()
    {
        var source = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("COP_TEST_DB_CONNECTION") ?? "");
        if (source.Host is not ("127.0.0.1" or "localhost" or "::1"))
            throw new InvalidOperationException("La prueba requiere PostgreSQL local aislado.");
        source.Database = "postgres";
        source.Pooling = false;
        admin = source.ConnectionString;
        await using (var connection = new NpgsqlConnection(admin))
        {
            await connection.OpenAsync();
            // El nombre solo contiene el prefijo fijo y el Guid generado por la prueba.
            await using var command = new NpgsqlCommand($"""CREATE DATABASE "{database}" TEMPLATE template0""", connection);
            await command.ExecuteNonQueryAsync();
            created = true;
        }
        source.Database = database;
        var connectionString = source.ConnectionString;
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddOptions<EmailSettings>();
        collection.AddDbContext<AuthDbContext>(o => o.UseNpgsql(connectionString));
        collection.AddIdentityCore<ApplicationUser>(o =>
                o.Tokens.PasswordResetTokenProvider = PasswordResetEmailTokenProvider.ProviderName)
            .AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<AuthDbContext>()
            .AddTokenProvider<PasswordResetEmailTokenProvider>(PasswordResetEmailTokenProvider.ProviderName);
        collection.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        collection.AddSingleton(new PaidActivationDemoSettings(new("http://127.0.0.1:5174"), TimeSpan.FromMinutes(10)));
        collection.AddSingleton(Substitute.For<IPatientAccessGuard>());
        collection.AddSingleton(Substitute.For<IEmailSender>());
        collection.AddSingleton<PaidActivationLinks>();
        collection.AddScoped<PaidActivationService>();
        collection.AddScoped<PaidActivationSignupService>();
        collection.AddScoped<PaidSubscriptionTraceService>();
        collection.AddScoped<PaidMembershipDemoService>();
        collection.AddScoped<PasswordResetEmailLink>();
        collection.AddScoped<EmailPasswordResetService>();
        services = collection.BuildServiceProvider();
        await InScope(async scope =>
        {
            var db = scope.GetRequiredService<AuthDbContext>();
            await db.Database.EnsureCreatedAsync();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE SCHEMA app;
                CREATE TABLE app.patient_profiles (
                    id uuid PRIMARY KEY, user_id uuid NOT NULL REFERENCES auth."Users"("Id"),
                    first_name text, last_name text, email text, emergency_contact text,
                    status text, created_at timestamptz, deleted_at timestamptz
                );
                """);
            db.Applications.Add(new AuthApplication { Id = Guid.NewGuid(), Code = "app", Name = "Synthetic app" });
            return await db.SaveChangesAsync();
        });
    }

    [PaidSubscriptionPostgresFact]
    public Task CodigoManual_NoConfirmaHastaCanjearCorreoConLaCuentaVinculada() =>
        VerifyCheckoutPathAsync(manual: true);

    [PaidSubscriptionPostgresFact]
    public Task EnlaceDelCheckout_NoConfirmaYElAltaAunSePuedeReintentar() =>
        VerifyCheckoutPathAsync(manual: false);

    [PaidSubscriptionPostgresFact]
    public async Task DeleteUnlinkedSimulation_ReleasesCheckoutAndRejectsOldPaymentAndActivationProof()
    {
        var key = Guid.NewGuid();
        var checkout = await InScope(scope => scope.GetRequiredService<PaidActivationService>().ConfirmPublicAsync(
            payment, Email, null, "monthly", "es", key, requireUnusedEmail: true, default));
        var token = Token(Assert.IsType<string>(checkout?.ActivationUrl));
        var proof = await InScope(scope => scope.GetRequiredService<PaidActivationService>()
            .PrepareAppAsync(payment, token, default));
        Assert.NotNull(proof);
        Assert.True(await InScope(scope => scope.GetRequiredService<PaidActivationService>()
            .CheckoutEmailInUseAsync(Email, default)));

        Assert.Equal(PaidSubscriptionDeleteOutcome.Deleted, await InScope(scope =>
            scope.GetRequiredService<PaidSubscriptionTraceService>().DeleteSimulatedAsync(payment, default)));

        await InScope(async scope =>
        {
            var activations = scope.GetRequiredService<PaidActivationService>();
            Assert.False(await activations.CheckoutEmailInUseAsync(Email, default));
            Assert.Null(await activations.ReceiptAsync(payment, default));
            Assert.Null(await activations.PrepareAppAsync(payment, token, default));
            Assert.Null(await activations.ConfirmPublicAsync(
                payment, Email, null, "monthly", "es", key, requireUnusedEmail: true, default));
            Assert.Null(await activations.ConfirmAsync(
                payment, Email, null, "monthly", "es", trial: false, key, default));
            Assert.Equal(PaidWelcomeResendOutcome.NotFound, await activations.ResendFromErpAsync(payment, default));
            var membership = await scope.GetRequiredService<PaidMembershipDemoService>()
                .ApplyAsync(payment, Guid.NewGuid(), key, 1, "renew", default);
            Assert.Null(membership.Receipt);
            var signup = await scope.GetRequiredService<PaidActivationSignupService>()
                .CompleteAppAccountAsync(proof, "Fixture", "Member", Password, default);
            Assert.Equal("invalid_activation_link", signup.ErrorCode);
            var manual = await scope.GetRequiredService<PaidActivationSignupService>()
                .CompleteManualAccountAsync(payment, Email, checkout!.ActivationCode!, "Fixture", "Member", Password, default);
            Assert.Equal("activation_paid_membership_not_found", manual.ErrorCode);
            Assert.NotNull(await activations.ConfirmPublicAsync(
                Guid.NewGuid(), Email, null, "monthly", "es", Guid.NewGuid(), requireUnusedEmail: true, default));
            return true;
        });
    }

    private async Task VerifyCheckoutPathAsync(bool manual)
    {
        var activations = services.GetRequiredService<PaidActivationLinks>();
        var checkout = await InScope(scope => scope.GetRequiredService<PaidActivationService>().ConfirmPublicAsync(
            payment, Email, null, "monthly", "es", Guid.NewGuid(), requireUnusedEmail: true, default));
        Assert.NotNull(checkout?.ActivationUrl);
        var checkoutToken = Token(checkout.ActivationUrl);
        var checkoutSetup = await InScope(scope => scope.GetRequiredService<PaidActivationService>()
            .PrepareAppAsync(payment, checkoutToken, default));
        Assert.NotNull(checkoutSetup);
        Assert.True(checkoutSetup.FromCheckout);
        Assert.Null(checkoutSetup.VerifyEmailFor);
        var completed = await InScope(scope =>
        {
            var signup = scope.GetRequiredService<PaidActivationSignupService>();
            return manual
                ? signup.CompleteManualAccountAsync(payment, Email, checkout!.ActivationCode!, "Fixture", "Member", Password, default)
                : signup.CompleteAppAccountAsync(checkoutSetup, "Fixture", "Member", Password, default);
        });
        Assert.Equal("linked", completed.View?.Status);
        if (!manual)
        {
            var repeated = await InScope(scope => scope.GetRequiredService<PaidActivationSignupService>()
                .CompleteAppAccountAsync(checkoutSetup, "Fixture", "Member", Password, default));
            Assert.Equal("linked", repeated.View?.Status);
        }

        var original = await ReadAsync();
        Assert.False(original.User.EmailConfirmed);
        Assert.NotNull(original.Payment.NextEmailAttemptAt);
        Assert.Equal(checkoutSetup.Revision + 1, original.Payment.EmailRevision);
        Assert.Null(original.Payment.ActivationCodeHash);
        Assert.Null(original.Payment.ActivationCodeExpiresAt);
        var actor = Principal(original.User);
        Assert.Null(await InScope(scope => scope.GetRequiredService<PaidActivationService>()
            .PrepareAppAsync(payment, checkoutToken, default)));
        Assert.Equal(PaidActivationState.Invalid, await Redeem(checkoutSetup, actor));
        // Un token de reset legítimo aún no puede saltarse el estado no verificado.
        var resetToken = await InScope(async scope =>
        {
            var links = scope.GetRequiredService<PasswordResetEmailLink>();
            return QueryHelpers.ParseQuery(new Uri(await links.IssueAsync(
                original.User, "https://synthetic.example.test/recuperar-cuenta")).Query)["token"].ToString();
        });
        Assert.Equal(PasswordResetResult.InvalidLink, await Reset(original.User.Id, resetToken));

        // Issue es la misma emisión protegida que usa el trabajador SMTP.
        var mailToken = Token(activations.Issue(original.Payment));
        Assert.Null(await InScope(scope => scope.GetRequiredService<PaidActivationService>()
            .PrepareAsync(payment, mailToken, default)));
        var prepared = await InScope(scope => scope.GetRequiredService<PaidActivationService>()
            .PrepareAppAsync(payment, mailToken, default));
        Assert.NotNull(prepared);
        var proof = Assert.IsType<PaidSetupProof>(activations.ReadAppSetup(activations.IssueAppSetup(prepared)));
        Assert.Equal(original.User.Id, proof.VerifyEmailFor);
        var existing = await InScope(scope => scope.GetRequiredService<PaidActivationSignupService>()
            .GetAppAccountSetupAsync(proof, default));
        Assert.Equal("sign_in_required", existing?.Status);
        var forbiddenSignup = await InScope(scope => scope.GetRequiredService<PaidActivationSignupService>()
            .CompleteAppAccountAsync(proof, "Other", "Identity", Password, default));
        Assert.Equal("invalid_activation_link", forbiddenSignup.ErrorCode);
        Assert.Equal(PaidActivationState.Invalid, await Redeem(proof with { FromCheckout = true }, actor));
        Assert.Equal(PaidActivationState.Invalid, await Redeem(proof, Principal(original.User, actor: Guid.NewGuid())));
        Assert.Equal(PaidActivationState.Invalid, await Redeem(proof, Principal(original.User, audience: "erp")));
        Assert.Equal(PaidActivationState.Invalid, await Redeem(proof, Principal(original.User, stamp: "old")));
        Assert.Equal(PaidActivationState.Invalid, await Redeem(proof, Principal(original.User, sessionVersion: 1)));
        Assert.False((await ReadAsync()).User.EmailConfirmed);

        var concurrent = await Task.WhenAll(Redeem(proof, actor), Redeem(proof, actor));
        Assert.Single(concurrent, result => result == PaidActivationState.Linked);
        Assert.Single(concurrent, result => result == PaidActivationState.Invalid);
        var confirmed = await ReadAsync();
        Assert.True(confirmed.User.EmailConfirmed);
        Assert.Equal(original.User.Id, confirmed.User.Id);
        Assert.Equal(original.ProfileId, confirmed.ProfileId);
        Assert.Equal(original.User.SecurityStamp, confirmed.User.SecurityStamp);
        Assert.Equal(original.Payment.LinkedUserId, confirmed.Payment.LinkedUserId);
        Assert.Equal(original.Payment.RedeemedAt, confirmed.Payment.RedeemedAt);
        Assert.Equal(original.Payment.MembershipRevision, confirmed.Payment.MembershipRevision);
        Assert.Equal(PaidActivationState.Invalid, await Redeem(proof, actor));
        Assert.Null(await InScope(scope => scope.GetRequiredService<PaidActivationService>()
            .PrepareAppAsync(payment, mailToken, default)));
        // Volver a un estado sin confirmar no vuelve utilizable la prueba anterior.
        await SetEmailConfirmed(original.User.Id, false);
        Assert.Equal(PaidActivationState.Invalid, await Redeem(proof, actor));
        Assert.Null(await InScope(scope => scope.GetRequiredService<PaidActivationService>()
            .PrepareAppAsync(payment, mailToken, default)));
        await SetEmailConfirmed(original.User.Id, true);
        Assert.Equal(PasswordResetResult.Completed, await Reset(original.User.Id, resetToken));
    }

    [PaidSubscriptionPostgresFact]
    public async Task ReemisionERP_ConservaCanjeYNoHabilitaPruebaDeRevisionAnterior()
    {
        var checkout = await InScope(scope => scope.GetRequiredService<PaidActivationService>().ConfirmPublicAsync(
            payment, Email, null, "monthly", "es", Guid.NewGuid(), requireUnusedEmail: true, default));
        var completed = await InScope(scope => scope.GetRequiredService<PaidActivationSignupService>()
            .CompleteManualAccountAsync(payment, Email, checkout!.ActivationCode!, "Fixture", "Member", Password, default));
        Assert.Equal("linked", completed.View?.Status);
        var original = await ReadAsync();
        var mailToken = Token(services.GetRequiredService<PaidActivationLinks>().Issue(original.Payment));
        var proof = await InScope(scope => scope.GetRequiredService<PaidActivationService>()
            .PrepareAppAsync(payment, mailToken, default));
        Assert.NotNull(proof);
        await InScope(scope => scope.GetRequiredService<AuthDbContext>().PaidActivations
            .Where(a => a.PaymentId == payment).ExecuteUpdateAsync(edit => edit
                .SetProperty(a => a.LastEmailRequestedAt, DateTime.UtcNow.AddMinutes(-1))
                .SetProperty(a => a.NextEmailAttemptAt, (DateTime?)null)));
        Assert.Equal(PaidWelcomeResendOutcome.NotEligible, await InScope(scope =>
            scope.GetRequiredService<PaidActivationService>().ResendFromErpAsync(payment, default)));
        Assert.Equal(PaidWelcomeResendOutcome.Queued, await InScope(scope =>
            scope.GetRequiredService<PaidActivationService>().ResendFromErpAsync(payment, default, allowLinkedVerification: true)));
        var reissued = await ReadAsync();
        Assert.Equal(original.Payment.RedeemedAt, reissued.Payment.RedeemedAt);
        Assert.Equal(original.User.Id, reissued.Payment.LinkedUserId);
        Assert.Equal(original.Payment.EmailRevision + 1, reissued.Payment.EmailRevision);
        Assert.Equal(PaidActivationState.Invalid, await Redeem(proof, Principal(original.User)));
        var reissuedToken = Token(services.GetRequiredService<PaidActivationLinks>().Issue(reissued.Payment));
        var newProof = await InScope(scope => scope.GetRequiredService<PaidActivationService>()
            .PrepareAppAsync(payment, reissuedToken, default));
        Assert.NotNull(newProof);
        await InScope(scope => scope.GetRequiredService<AuthDbContext>().Users.Where(u => u.Id == original.User.Id)
            .ExecuteUpdateAsync(edit => edit.SetProperty(u => u.Email, "different@example.test")));
        Assert.Equal(PaidActivationState.Invalid, await Redeem(newProof, Principal(original.User)));
        Assert.False((await ReadAsync()).User.EmailConfirmed);
    }

    private Task<PasswordResetResult> Reset(Guid id, string token) => InScope(scope =>
        scope.GetRequiredService<EmailPasswordResetService>().ConfirmAsync(id, token, "ChangedFixture2!", default));

    private Task SetEmailConfirmed(Guid id, bool confirmed) => InScope(scope =>
        scope.GetRequiredService<AuthDbContext>().Users.Where(u => u.Id == id)
            .ExecuteUpdateAsync(edit => edit.SetProperty(u => u.EmailConfirmed, confirmed)));

    private async Task<PaidActivationState> Redeem(PaidSetupProof proof, ClaimsPrincipal actor) =>
        (await InScope(scope => scope.GetRequiredService<PaidActivationService>().RedeemAppAsync(proof, actor, default))).State;

    private Task<(PaidActivation Payment, ApplicationUser User, Guid ProfileId)> ReadAsync() => InScope(async scope =>
    {
        var db = scope.GetRequiredService<AuthDbContext>();
        var row = await db.PaidActivations.AsNoTracking().SingleAsync(a => a.PaymentId == payment);
        var user = await db.Users.AsNoTracking().SingleAsync();
        var linkedProfileId = await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM app.patient_profiles WHERE user_id = {user.Id}
            """).SingleAsync();
        return (row, user, linkedProfileId);
    });

    private static ClaimsPrincipal Principal(
        ApplicationUser user, Guid? actor = null, string audience = "app", string? stamp = null, long sessionVersion = 0) =>
        new(new ClaimsIdentity([
            new(ClaimTypes.NameIdentifier, (actor ?? user.Id).ToString()),
            new("aud", audience),
            new("security_stamp", stamp ?? user.SecurityStamp!),
            new("application_session_version", sessionVersion.ToString(CultureInfo.InvariantCulture)),
        ], "Synthetic"));

    private static string Token(string url) => QueryHelpers.ParseQuery(new Uri(url).Fragment[1..])["token"].ToString();

    private async Task<T> InScope<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public async Task DisposeAsync()
    {
        if (services is not null)
            await services.DisposeAsync();
        if (!created)
            return;
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""DROP DATABASE "{database}" WITH (FORCE)""", connection);
        await command.ExecuteNonQueryAsync();
    }
}
