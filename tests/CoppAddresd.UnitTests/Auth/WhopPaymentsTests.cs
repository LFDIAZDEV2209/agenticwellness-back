using System.Text;
using System.Text.Json;
using CoppAddresd.Auth.Configuration;
using CoppAddresd.Auth.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace CoppAddresd.UnitTests.Auth;

public sealed class WhopPaymentsTests
{
    // Vector publicado por Whop en su guía de webhooks.
    private const string Secret = "ws_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Id = "msg_bQPHmO2eBnHYtWWuxAN9K3Xd";
    private const string Timestamp = "1786381404";
    private const string Signature = "v1,046B11XXOpx7zrQSTM+XYW8FwYZ+NqHCuvMDAF5Wr/A=";
    private const string Body = """{"id":"msg_bQPHmO2eBnHYtWWuxAN9K3Xd","type":"payment.succeeded","api_version":"v1"}""";
    private static readonly DateTimeOffset SentAt = DateTimeOffset.FromUnixTimeSeconds(1786381404);

    private static bool Verify(string? signature = Signature, string body = Body, string? timestamp = Timestamp,
        double minutesLater = 0, string secret = Secret) =>
        WhopWebhookSignature.IsValid(secret, Id, timestamp, signature, Encoding.UTF8.GetBytes(body),
            SentAt.AddMinutes(minutesLater));

    [Fact]
    public void Signature_accepts_the_official_vector_and_rotated_signatures()
    {
        Assert.True(Verify());
        Assert.True(Verify("v1,AAAA " + Signature));
        Assert.True(Verify(minutesLater: 5));
    }

    [Fact]
    public void Signature_rejects_tampering_replay_and_malformed_headers()
    {
        Assert.False(Verify(body: Body.Replace("succeeded", "failed", StringComparison.Ordinal)));
        Assert.False(Verify(secret: Secret[3..]));
        Assert.False(Verify(secret: ""));
        Assert.False(Verify(minutesLater: 6));
        Assert.False(Verify(minutesLater: -6));
        Assert.False(Verify(timestamp: "9223372036854775807"));
        Assert.False(Verify(timestamp: "x"));
        Assert.False(Verify(signature: null));
        Assert.False(Verify(signature: "v1,no-es-base64"));
        Assert.False(Verify(signature: "v2," + Signature[3..]));
    }

    private static WhopSettings Settings(string host, params (string Key, string? Value)[] overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["Whop:Enabled"] = "true", ["Whop:Environment"] = "production", ["Whop:ApiKey"] = "key",
            ["Whop:WebhookSecret"] = "ws_secret", ["Whop:AccountId"] = "biz_1",
            ["Whop:MonthlyVariantId"] = "plan_m", ["Whop:AnnualVariantId"] = "plan_y",
        };
        foreach (var (key, value) in overrides) values["Whop:" + key] = value;
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName.Returns(host);
        return WhopSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), environment);
    }

    [Fact]
    public void Settings_keep_attending_existing_payments_when_new_orders_are_paused()
    {
        var paused = Settings(Environments.Production, ("Enabled", "false"));
        Assert.True(paused.IsConfigured);
        Assert.False(paused.AcceptsOrders);
        Assert.False(Settings(Environments.Production, ("Enabled", "false"), ("ApiKey", "")).IsConfigured);
        Assert.DoesNotContain("ws_secret", paused.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Environment", "sandbox")]
    [InlineData("Environment", "")]
    [InlineData("ApiKey", "")]
    [InlineData("AccountId", "")]
    [InlineData("WebhookSecret", "")]
    [InlineData("AnnualVariantId", "plan_m")]
    public void Settings_stop_startup_when_production_is_incomplete(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => Settings(Environments.Production, (key, value)));

    [Fact]
    public void Sandbox_runs_in_production_only_with_explicit_authorization()
    {
        Assert.Throws<InvalidOperationException>(() => Settings(Environments.Production,
            ("Environment", "sandbox"), ("AllowSandboxInProduction", "false")));
        var demo = Settings(Environments.Production, ("Environment", "sandbox"), ("AllowSandboxInProduction", "true"));
        Assert.False(demo.IsLive);
        Assert.Equal(WhopSettings.SandboxProvider, demo.Provider);
        Assert.Equal("https://sandbox-api.whop.com/api/v1/", demo.BaseAddress.AbsoluteUri);
    }

    [Fact]
    public void Real_payments_disable_every_simulated_confirmation()
    {
        PaidActivationDemoSettings Read(bool real)
        {
            var environment = Substitute.For<IHostEnvironment>();
            environment.EnvironmentName.Returns(Environments.Development);
            return PaidActivationDemoSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["PaidActivationDemo:Enabled"] = "true", ["PaidActivationDemo:PublicCheckoutEnabled"] = "true",
                    ["PaidActivationDemo:WebBaseUrl"] = "http://127.0.0.1:5174", ["Email:SmtpHost"] = "127.0.0.1",
                }).Build(), environment, "Smtp", realPayments: real);
        }

        const string origin = "http://127.0.0.1:5174";
        Assert.True(Read(false).AllowsPublicCheckout(origin));
        Assert.True(Read(false).AllowsCheckoutCode(null));
        var real = Read(true);
        Assert.False(real.AllowsPublicCheckout(origin));
        Assert.False(real.AllowsCheckoutCode(null));
        Assert.True(real.AllowsCheckoutOrigin(origin));
        Assert.False(real.AllowsCheckoutOrigin("https://otro.example"));
    }

    [Theory]
    [InlineData("payment.succeeded", """{"id":"pay_1"}""", "pay_1")]
    [InlineData("membership.updated", """{"id":"mem_1"}""", "mem_1")]
    [InlineData("refund.created", """{"id":"rf_1","payment":{"id":"pay_2"}}""", "pay_2")]
    [InlineData("refund.updated", """{"id":"rf_1","payment_id":"pay_3"}""", "pay_3")]
    [InlineData("dispute.created", """{"id":"dspt_1","payment":{"id":"pay_4"}}""", "pay_4")]
    [InlineData("refund.created", """{"id":"rf_1","payment":null}""", null)]
    [InlineData("payout.created", """{"id":"po_1"}""", null)]
    public void Inbox_extracts_the_resource_to_read_again(string type, string data, string? expected)
    {
        using var document = JsonDocument.Parse(data);
        Assert.Equal(expected, WhopWebhookInbox.ResourceId(type, document.RootElement));
    }

    [Theory]
    [InlineData("https://vita.agenticwellness.ai", "es", "https://vita.agenticwellness.ai/membresia")]
    [InlineData("https://vita.agenticwellness.ai/", "en", "https://vita.agenticwellness.ai/membership")]
    [InlineData("http://localhost:5174", "es", null)]
    [InlineData("http://127.0.0.1:5174", "es", null)]
    [InlineData(null, "es", null)]
    public void Return_url_keeps_the_buyer_on_the_web_only_where_whop_accepts_it(
        string? origin, string language, string? expected) =>
        Assert.Equal(expected, PaidOrderService.ReturnUrl(origin is null ? null : new Uri(origin), language)?.AbsoluteUri);

    [Theory]
    [InlineData("19.96", "usd", 1996)]
    [InlineData("119.7600", "USD", 11976)]
    [InlineData("19.965", "usd", null)]
    [InlineData("19.96", "eur", null)]
    [InlineData("x", "usd", null)]
    public void Money_only_converts_exact_dollar_amounts(string amount, string currency, int? cents) =>
        Assert.Equal(cents, new WhopMoney(amount, currency).UsdCents());
}
