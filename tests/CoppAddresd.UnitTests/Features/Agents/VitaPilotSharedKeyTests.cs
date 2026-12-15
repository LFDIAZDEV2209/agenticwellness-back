using System.Security.Cryptography;
using CoppAddresd.Api.Extensions;
using CoppAddresd.Api.Security;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Domain.Exceptions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using StackExchange.Redis;

namespace CoppAddresd.UnitTests.Features.Agents;

/// <summary>Un despliegue cambia de tarea en mitad de una llamada: la sesión del piloto debe seguir.</summary>
public sealed class VitaPilotSharedKeyTests
{
    private const string Frame = "{\"Revision\":7,\"Screen\":\"home\",\"Steps\":[]}";
    private static readonly string Session = PilotRules.Digest("titular-a:sesion");

    private static string Secret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <summary>Una tarea de la API con su propio contenedor y el Valkey común.</summary>
    private static IPilotStore Instance(string secret, IConnectionMultiplexer valkey)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Vita:PilotEnabled"] = "true", ["Vita:CaptureEnabled"] = "true", ["Vita:CaptureProposalSecret"] = secret }).Build();
        return new ServiceCollection().AddSingleton(valkey).AddVita(config).BuildServiceProvider()
            .CreateScope().ServiceProvider.GetRequiredService<IPilotStore>();
    }

    private static (IConnectionMultiplexer Valkey, IDatabase Db) Holding(string value)
    {
        var db = Substitute.For<IDatabase>();
        db.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns((RedisValue)value);
        var valkey = Substitute.For<IConnectionMultiplexer>();
        valkey.GetDatabase(Arg.Any<int>(), Arg.Any<object>()).Returns(db);
        return (valkey, db);
    }

    private static async Task Lost(string secret, string value, string session)
    {
        var error = await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            Instance(secret, Holding(value).Valkey).ReadAsync(session, default));
        Assert.Equal("VITA_PILOT_SESSION_LOST", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task SesionEmitidaPorUnaTarea_LaAbreOtraConElMismoSecreto()
    {
        var secret = Secret();
        var token = new VitaPilotProtection(secret).Protect(Session, Frame);
        Assert.StartsWith("vp1.", token);
        var read = await Instance(secret, Holding(token).Valkey).ReadAsync(Session, default);
        Assert.Equal((7, "home"), (read!.Revision, read.Screen));
    }

    [Fact]
    public async Task SesionDeOtroTitularOSesion_NoSeAbre()
    {
        var secret = Secret();
        var token = new VitaPilotProtection(secret).Protect(Session, Frame);
        await Lost(secret, token, PilotRules.Digest("titular-b:sesion"));
        await Lost(secret, token, PilotRules.Digest("titular-a:otra"));
    }

    [Fact]
    public async Task TokenAlteradoDeOtraVersionODeOtroSecreto_DaElMismoCodigo()
    {
        var secret = Secret();
        var token = new VitaPilotProtection(secret).Protect(Session, Frame);
        // El formato anterior a este cambio, cifrado con el anillo en memoria de otra tarea.
        var previous = new EphemeralDataProtectionProvider().CreateProtector("Vita.Pilot.v1").Protect(Frame);
        foreach (var position in new[] { 5, token.Length / 2, token.Length - 3 })
        {
            var altered = token.ToCharArray();
            altered[position] = altered[position] == 'A' ? 'B' : 'A';
            await Lost(secret, new string(altered), Session);
        }
        foreach (var value in new[] { previous, token.Replace("vp1.", "vp2."), token[..20], "vp1.", "vp1.%%%", "x" })
            await Lost(secret, value, Session);
        await Lost(Secret(), token, Session);
    }

    [Fact]
    public void CadaCifradoUsaOtroNonceYLaSubclaveNoEsElSecreto()
    {
        var secret = Secret();
        var protection = new VitaPilotProtection(secret);
        var bodies = Enumerable.Range(0, 200).Select(_ => Decode(protection.Protect(Session, Frame))).ToArray();
        Assert.Equal(200, bodies.Select(b => Convert.ToHexString(b[..12])).Distinct().Count());
        // Con el secreto sin derivar no se abre.
        var body = bodies[0];
        using var raw = new AesGcm(Convert.FromBase64String(secret), 16);
        Assert.ThrowsAny<CryptographicException>(() => raw.Decrypt(body.AsSpan(0, 12), body.AsSpan(12, body.Length - 28),
            body.AsSpan(body.Length - 16), new byte[body.Length - 28], System.Text.Encoding.UTF8.GetBytes($"vp1|{Session}")));

        static byte[] Decode(string token) => Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(token[4..]);
    }

    [Fact]
    public async Task UnaSesionLegible_NuncaSeRetira()
    {
        var secret = Secret();
        var (valkey, db) = Holding(new VitaPilotProtection(secret).Protect(Session, Frame));
        await Instance(secret, valkey).DiscardUnreadableAsync(Session, default);
        db.DidNotReceive().CreateTransaction(Arg.Any<object>());
        await Instance(Secret(), valkey).DiscardUnreadableAsync(Session, default);
        db.Received(1).CreateTransaction(Arg.Any<object>());
    }
}
