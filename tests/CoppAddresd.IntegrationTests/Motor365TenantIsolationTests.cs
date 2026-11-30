using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace CoppAddresd.IntegrationTests;

public sealed class Motor365TenantIsolationTests
{
    internal static readonly string[] Settings =
    [
        "COP_KAN155_TEST_URL",
        "COP_KAN155_TENANT_A_TOKEN",
        "COP_KAN155_TENANT_B_TOKEN",
        "COP_KAN155_TENANT_A_PERSON",
        "COP_KAN155_TENANT_B_PERSON"
    ];

    [Kan155TenantTheory]
    [InlineData("")]
    [InlineData("/plan")]
    public async Task ReadPersonOrPlan_CadaCoachPuedeLeerSoloSuTenant(string suffix)
    {
        var values = Settings.Select(Environment.GetEnvironmentVariable).ToArray();
        if (!Uri.TryCreate(values[0], UriKind.Absolute, out var url) ||
            !url.IsLoopback || url.Scheme is not ("http" or "https") ||
            url.UserInfo.Length != 0 || url.AbsolutePath != "/" || url.Query.Length != 0 ||
            url.Fragment.Length != 0)
            throw new InvalidOperationException("La prueba exige el origen raíz de una API local.");

        var personA = ParsePerson(values[3]);
        var personB = ParsePerson(values[4]);
        var tokenA = ParseToken(values[1]);
        var tokenB = ParseToken(values[2]);
        if (personA == personB || tokenA == tokenB)
            throw new InvalidOperationException("Se requieren dos personas y dos sesiones distintas.");

        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = url,
            Timeout = TimeSpan.FromSeconds(20)
        };

        await AssertAccessAsync(client, tokenA, personA, suffix, ownTenant: true);
        await AssertAccessAsync(client, tokenB, personB, suffix, ownTenant: true);
        await AssertAccessAsync(client, tokenA, personB, suffix, ownTenant: false);
        await AssertAccessAsync(client, tokenB, personA, suffix, ownTenant: false);
    }

    private static Guid ParsePerson(string? value) =>
        Guid.TryParse(value, out var person) && person != Guid.Empty
            ? person
            : throw new InvalidOperationException("Se requiere un identificador de persona sintética válido.");

    private static string ParseToken(string? value) =>
        value is { Length: > 0 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            ? value
            : throw new InvalidOperationException("Se requiere un JWT válido para la prueba.");

    private static async Task AssertAccessAsync(HttpClient client, string token, Guid person, string suffix, bool ownTenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/people/{person:D}{suffix}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        if (!ownTenant)
        {
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
            return;
        }

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        Assert.True(payload.RootElement.TryGetProperty("id", out var id) &&
            id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var returned) && returned == person,
            "El control positivo debe devolver la persona solicitada.");
    }
}

public sealed class Kan155TenantTheoryAttribute : TheoryAttribute
{
    public Kan155TenantTheoryAttribute()
    {
        if (Motor365TenantIsolationTests.Settings.Any(name =>
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))))
            Skip = "Requiere API local KAN-155 con dos coaches y personas de tenants distintos.";
    }
}
