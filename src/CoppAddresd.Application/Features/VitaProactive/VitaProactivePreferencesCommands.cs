using System.Globalization;
using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Domain.Entities.VitaProactive;
using CoppAddresd.Domain.Exceptions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Options;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.Application.Features.VitaProactive;

/// <summary>Opt-in por canal del contrato de la app.</summary>
public sealed record VitaProactiveChannelsDto(bool Push, bool Chat, bool Whatsapp, bool Voice);

/// <summary>
/// Preferencias proactivas tal como las ve la app. <c>QuietStart</c>/<c>QuietEnd</c>
/// en formato <c>HH:mm</c> local. <c>CurrentConsentVersion</c> es la versión
/// del texto que la app debe mostrar y devolver para dar el opt-in.
/// </summary>
public sealed record VitaProactivePreferencesDto(
    bool Enabled,
    VitaProactiveChannelsDto Channels,
    int MaxPerDay,
    string QuietStart,
    string QuietEnd,
    DateTime? QuietModeUntil,
    IReadOnlyList<string> MutedTopics,
    string? ConsentVersion,
    DateTime? ConsentedAt,
    string CurrentConsentVersion);

/// <summary>
/// Cuerpo de <c>PUT /people/me/vita-proactive/preferences</c>. Activar exige
/// <c>ConsentVersion</c> igual a la vigente: el opt-in nunca se presume.
/// </summary>
public sealed record VitaProactivePreferencesInput(
    bool Enabled,
    VitaProactiveChannelsDto? Channels,
    int MaxPerDay,
    string? QuietStart,
    string? QuietEnd,
    DateTime? QuietModeUntil,
    IReadOnlyList<string>? MutedTopics,
    string? ConsentVersion);

public sealed record GetVitaProactivePreferencesQuery(Guid UserId) : IRequest<VitaProactivePreferencesDto>;

public sealed record UpdateVitaProactivePreferencesCommand(Guid UserId, VitaProactivePreferencesInput Input)
    : IRequest<VitaProactivePreferencesDto>;

/// <summary>Feedback del paciente sobre un mensaje proactivo propio. Devuelve false si el evento no es suyo.</summary>
public sealed record RecordVitaProactiveFeedbackCommand(Guid UserId, Guid EventId, string Kind) : IRequest<bool>;

public sealed class GetVitaProactivePreferencesQueryValidator : AbstractValidator<GetVitaProactivePreferencesQuery>
{
    public GetVitaProactivePreferencesQueryValidator() => RuleFor(x => x.UserId).NotEmpty();
}

/// <summary>Validación en el borde del contrato de preferencias (design: Backend — app).</summary>
public sealed class UpdateVitaProactivePreferencesCommandValidator : AbstractValidator<UpdateVitaProactivePreferencesCommand>
{
    public UpdateVitaProactivePreferencesCommandValidator(TimeProvider clock)
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.Input).NotNull();
        When(x => x.Input is not null, () =>
        {
            RuleFor(x => x.Input.Channels).NotNull().WithMessage("channels es obligatorio.");
            RuleFor(x => x.Input.MaxPerDay).InclusiveBetween(0, 2);
            RuleFor(x => x.Input.QuietStart).Must(VitaProactivePreferenceMapper.IsTime)
                .WithMessage("quietStart debe tener formato HH:mm.");
            RuleFor(x => x.Input.QuietEnd).Must(VitaProactivePreferenceMapper.IsTime)
                .WithMessage("quietEnd debe tener formato HH:mm.");
            RuleFor(x => x.Input.MutedTopics).Must(t => t is null || t.All(C.Triggers.Contains))
                .WithMessage("mutedTopics solo admite temas del catálogo.");
            RuleFor(x => x.Input.MutedTopics).Must(t => t is null || t.Count <= C.Triggers.Count);
            RuleFor(x => x.Input.QuietModeUntil)
                .Must(d => d is null || d.Value.Kind != DateTimeKind.Unspecified && d.Value.ToUniversalTime() <= clock.GetUtcNow().UtcDateTime.AddDays(366))
                .WithMessage("quietModeUntil debe ser una fecha con zona y no superar un año.");
            RuleFor(x => x.Input.ConsentVersion).MaximumLength(40);
        });
    }
}

public sealed class RecordVitaProactiveFeedbackCommandValidator : AbstractValidator<RecordVitaProactiveFeedbackCommand>
{
    public RecordVitaProactiveFeedbackCommandValidator()
    {
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.EventId).NotEmpty();
        RuleFor(x => x.Kind).Must(k => C.Feedback.All.Contains(k))
            .WithMessage("kind debe ser opened, replied, dismissed o mute_topic.");
    }
}

public sealed class GetVitaProactivePreferencesQueryHandler(
    VitaPatientAccess access, IVitaProactiveRepository repository, IOptions<VitaProactiveSettings> options)
    : IRequestHandler<GetVitaProactivePreferencesQuery, VitaProactivePreferencesDto>
{
    public async Task<VitaProactivePreferencesDto> Handle(GetVitaProactivePreferencesQuery request, CancellationToken ct)
    {
        await access.RequireActiveAsync(request.UserId, ct);
        var preference = await repository.GetPreferenceAsync(request.UserId, ct)
            ?? new VitaProactivePreference { UserId = request.UserId };
        return VitaProactivePreferenceMapper.ToDto(preference, options.Value.ConsentVersion);
    }
}

/// <summary>
/// Guarda las preferencias. Activar con algún canal exige la versión de
/// consentimiento vigente; el primer opt-in (o un cambio de versión) sella
/// <c>consent_version</c> y <c>consented_at</c>.
/// </summary>
public sealed class UpdateVitaProactivePreferencesCommandHandler(
    VitaPatientAccess access, IVitaProactiveRepository repository, IOptions<VitaProactiveSettings> options,
    TimeProvider clock) : IRequestHandler<UpdateVitaProactivePreferencesCommand, VitaProactivePreferencesDto>
{
    public async Task<VitaProactivePreferencesDto> Handle(UpdateVitaProactivePreferencesCommand request, CancellationToken ct)
    {
        await access.RequireActiveAsync(request.UserId, ct);
        var input = request.Input;
        var current = options.Value.ConsentVersion;
        var now = clock.GetUtcNow().UtcDateTime;
        var preference = await repository.GetPreferenceAsync(request.UserId, ct)
            ?? new VitaProactivePreference { UserId = request.UserId };

        if (input.Enabled && preference.ConsentVersion != current && input.ConsentVersion != current)
            throw new UnprocessableEntityException(
                "VITA_PROACTIVE_CONSENT_REQUIRED: activar exige aceptar el consentimiento vigente.");
        if (input.Enabled && input.ConsentVersion == current && preference.ConsentVersion != current)
        {
            preference.ConsentVersion = current;
            preference.ConsentedAt = now;
        }

        var channels = input.Channels!;
        preference.Enabled = input.Enabled;
        preference.Channels = new VitaProactiveChannels
        {
            Push = channels.Push, Chat = channels.Chat, Whatsapp = channels.Whatsapp, Voice = channels.Voice,
        };
        preference.MaxPerDay = (short)input.MaxPerDay;
        preference.QuietStart = VitaProactivePreferenceMapper.ParseTime(input.QuietStart!);
        preference.QuietEnd = VitaProactivePreferenceMapper.ParseTime(input.QuietEnd!);
        preference.QuietModeUntil = input.QuietModeUntil?.ToUniversalTime();
        preference.MutedTopics = (input.MutedTopics ?? []).Distinct(StringComparer.Ordinal).ToList();
        preference.UpdatedAt = now;

        await repository.SavePreferenceAsync(preference, ct);
        return VitaProactivePreferenceMapper.ToDto(preference, current);
    }
}

public sealed class RecordVitaProactiveFeedbackCommandHandler(
    VitaPatientAccess access, IVitaProactiveRepository repository, TimeProvider clock)
    : IRequestHandler<RecordVitaProactiveFeedbackCommand, bool>
{
    public async Task<bool> Handle(RecordVitaProactiveFeedbackCommand request, CancellationToken ct)
    {
        await access.RequireActiveAsync(request.UserId, ct);
        // Solo el dueño del evento: otro usuario recibe el mismo «no existe» (anti-IDOR).
        var evt = await repository.GetEventAsync(request.EventId, request.UserId, ct);
        if (evt is null) return false;
        await repository.ApplyFeedbackAsync(evt, request.Kind, clock.GetUtcNow().UtcDateTime, ct);
        return true;
    }
}

internal static class VitaProactivePreferenceMapper
{
    public static bool IsTime(string? value) =>
        value is not null && TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public static TimeOnly ParseTime(string value) =>
        TimeOnly.ParseExact(value, "HH:mm", CultureInfo.InvariantCulture);

    public static VitaProactivePreferencesDto ToDto(VitaProactivePreference p, string currentConsentVersion) => new(
        p.Enabled,
        new(p.Channels.Push, p.Channels.Chat, p.Channels.Whatsapp, p.Channels.Voice),
        p.MaxPerDay,
        p.QuietStart.ToString("HH:mm", CultureInfo.InvariantCulture),
        p.QuietEnd.ToString("HH:mm", CultureInfo.InvariantCulture),
        p.QuietModeUntil,
        p.MutedTopics,
        p.ConsentVersion,
        p.ConsentedAt,
        currentConsentVersion);
}
