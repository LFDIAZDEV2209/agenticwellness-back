using System.Security.Cryptography;
using System.Text;
using CoppAddresd.Application.Features.Patients;
using CoppAddresd.Domain.Entities.WhatsApp;
using CoppAddresd.WhatsApp.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace CoppAddresd.WhatsApp.Binding;

public sealed record WhatsAppLinkStatus(bool Available, bool Linked);
public sealed record WhatsAppLinkCode(string Code, DateTimeOffset ExpiresAt);

/// <summary>
/// Códigos de vinculación emitidos en la app (AWA-110). La persona autenticada pide un
/// código y lo envía al bot; el bot lo canjea una sola vez y vincula ese número. Así el
/// canal deja de depender del documento, del OTP por SMS y de las rutas de Auth heredadas.
/// </summary>
public sealed class WhatsAppLinkCodes(WhatsAppDbContext db, ISender mediator, TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    public const string Prefix = "AW";
    // Sin 0/O ni 1/I/L para que se pueda dictar y copiar sin confusiones.
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int Length = 8;

    public async Task<WhatsAppLinkStatus> StatusAsync(Guid patientId, CancellationToken ct) =>
        new(true, await db.PatientLinks.AsNoTracking().AnyAsync(x => x.PatientId == patientId, ct));

    /// <summary>Emite un código nuevo e invalida los pendientes de esa persona. Null si la cuenta no corresponde a un paciente activo.</summary>
    public async Task<WhatsAppLinkCode?> IssueAsync(Guid patientId, Guid userId, CancellationToken ct)
    {
        var patient = await mediator.Send(new FindActivePatientForChannelQuery(patientId, userId), ct);
        if (patient is null) return null;
        var now = clock.GetUtcNow();
        var raw = RandomNumberGenerator.GetString(Alphabet, Length);
        await db.LinkCodes.Where(x => x.PatientId == patientId && x.UsedAt == null).ExecuteDeleteAsync(ct);
        db.LinkCodes.Add(new LinkCode
        {
            CodeHash = Hash(raw),
            PatientId = patientId,
            UserId = userId,
            FirstName = patient.FirstName,
            CreatedAt = now,
            ExpiresAt = now + Lifetime,
        });
        await db.SaveChangesAsync(ct);
        return new($"{Prefix}-{raw[..4]}-{raw[4..]}", now + Lifetime);
    }

    /// <summary>
    /// Reconoce un mensaje que es un código de la app: «AW-ABCD-2345», con o sin guiones o
    /// espacios, opcionalmente precedido de VINCULAR o LINK. El prefijo evita confundirlo
    /// con un número de documento.
    /// </summary>
    public static bool TryParse(string text, out string code)
    {
        code = "";
        var compact = new string(text.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();
        foreach (var command in new[] { "VINCULAR", "LINK" })
            if (compact.StartsWith(command + Prefix, StringComparison.Ordinal))
                compact = compact[command.Length..];
        if (compact.Length != Prefix.Length + Length || !compact.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var body = compact[Prefix.Length..];
        if (!body.All(Alphabet.Contains)) return false;
        code = body;
        return true;
    }

    /// <summary>Marca el código como usado si está vigente. Debe llamarse dentro de la transacción que crea el vínculo.</summary>
    public async Task<LinkCode?> RedeemAsync(string code, CancellationToken ct)
    {
        var hash = Hash(code);
        var now = clock.GetUtcNow();
        var claimed = await db.LinkCodes.Where(x => x.CodeHash == hash && x.UsedAt == null && x.ExpiresAt > now)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.UsedAt, now), ct);
        return claimed == 0 ? null : await db.LinkCodes.AsNoTracking().SingleAsync(x => x.CodeHash == hash, ct);
    }

    /// <summary>
    /// Invalida un código vigente que llegó por un número ya vinculado: no crea vínculo y el
    /// texto ya pasó por la cola, así que no debe poder canjearse después desde otro número.
    /// </summary>
    internal static Task<int> BurnAsync(WhatsAppDbContext db, string code, DateTimeOffset now, CancellationToken ct)
    {
        var hash = Hash(code);
        return db.LinkCodes.Where(x => x.CodeHash == hash && x.UsedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.UsedAt, now), ct);
    }

    private static byte[] Hash(string code) => SHA256.HashData(Encoding.UTF8.GetBytes(code));
}
