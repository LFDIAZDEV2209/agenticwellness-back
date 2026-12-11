using CoppAddresd.Application.Features.Agents.Vita;
using CoppAddresd.Application.Features.VitaProactive;
using CoppAddresd.Application.Interfaces;
using CoppAddresd.Domain.Entities;
using CoppAddresd.Domain.Entities.VitaProactive;
using CoppAddresd.Domain.Exceptions;
using Microsoft.Extensions.Options;
using NSubstitute;
using C = CoppAddresd.Domain.Entities.VitaProactive.VitaProactiveCatalog;

namespace CoppAddresd.UnitTests.VitaProactive;

/// <summary>Validación en el borde, opt-in explícito y feedback solo del dueño.</summary>
public sealed class VitaProactivePreferencesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);
    private readonly Guid _user = Guid.NewGuid();
    private readonly InMemoryVitaProactiveRepository _repo = new();
    private readonly VitaPatientAccess _access;
    private readonly IOptions<VitaProactiveSettings> _options = Options.Create(new VitaProactiveSettings());

    public VitaProactivePreferencesTests()
    {
        var patients = Substitute.For<IPatientRepository>();
        patients.GetByUserIdAsync(_user, Arg.Any<CancellationToken>())
            .Returns(new PatientProfile { Id = Guid.NewGuid(), UserId = _user, FirstName = "Ana", LastName = "P", Status = "Activo" });
        _access = new VitaPatientAccess(patients, Substitute.For<ILegalConsentService>(), new FixedClock(Now));
    }

    private static VitaProactivePreferencesInput Input(bool enabled = true, string? consent = "vita-proactive-v1",
        int max = 2, string start = "21:30", string end = "08:00", IReadOnlyList<string>? muted = null) =>
        new(enabled, new VitaProactiveChannelsDto(true, true, false, false), max, start, end, null, muted ?? [], consent);

    private static FluentValidation.Results.ValidationResult Validate(VitaProactivePreferencesInput input) =>
        new UpdateVitaProactivePreferencesCommandValidator(new FixedClock(Now))
            .Validate(new UpdateVitaProactivePreferencesCommand(Guid.NewGuid(), input));

    [Fact]
    public void Contrato_valido_pasa_la_validacion()
    {
        Assert.True(Validate(Input()).IsValid);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    public void Tope_fuera_de_0_a_2_es_invalido(int max)
    {
        Assert.False(Validate(Input(max: max)).IsValid);
    }

    [Theory]
    [InlineData("25:00")]
    [InlineData("9:30")]
    [InlineData("")]
    public void Horario_de_silencio_mal_formado_es_invalido(string start)
    {
        Assert.False(Validate(Input(start: start)).IsValid);
    }

    [Fact]
    public void Temas_fuera_del_catalogo_son_invalidos()
    {
        Assert.False(Validate(Input(muted: ["adherence"])).IsValid);
        Assert.True(Validate(Input(muted: [C.StreakRisk])).IsValid);
    }

    [Fact]
    public void Canales_obligatorios()
    {
        Assert.False(Validate(Input() with { Channels = null }).IsValid);
    }

    [Theory]
    [InlineData("opened", true)]
    [InlineData("mute_topic", true)]
    [InlineData("clicked", false)]
    public void Feedback_solo_admite_el_catalogo(string kind, bool valid)
    {
        var result = new RecordVitaProactiveFeedbackCommandValidator()
            .Validate(new RecordVitaProactiveFeedbackCommand(Guid.NewGuid(), Guid.NewGuid(), kind));
        Assert.Equal(valid, result.IsValid);
    }

    [Fact]
    public async Task Activar_sin_la_version_de_consentimiento_vigente_se_rechaza()
    {
        var handler = new UpdateVitaProactivePreferencesCommandHandler(_access, _repo, _options, new FixedClock(Now));
        await Assert.ThrowsAsync<UnprocessableEntityException>(() =>
            handler.Handle(new UpdateVitaProactivePreferencesCommand(_user, Input(consent: null)), default));
        Assert.Empty(_repo.Preferences);
    }

    [Fact]
    public async Task Activar_con_consentimiento_sella_version_y_fecha()
    {
        var handler = new UpdateVitaProactivePreferencesCommandHandler(_access, _repo, _options, new FixedClock(Now));
        var dto = await handler.Handle(new UpdateVitaProactivePreferencesCommand(_user, Input()), default);

        Assert.True(dto.Enabled);
        Assert.Equal("vita-proactive-v1", dto.ConsentVersion);
        Assert.Equal(Now.UtcDateTime, dto.ConsentedAt);
        Assert.True(VitaProactiveBudget.HasConsent(_repo.Preferences[_user]));
    }

    [Fact]
    public async Task Feedback_mute_topic_silencia_el_tema_y_otro_usuario_recibe_no_encontrado()
    {
        _repo.Preferences[_user] = new VitaProactivePreference { UserId = _user, Enabled = true };
        var evt = _repo.Queue(new VitaProactiveCandidate(_user, Guid.NewGuid(), "UTC", "Ana", "es"),
            C.StreakRisk, new DateOnly(2026, 12, 10), Now.UtcDateTime);
        var handler = new RecordVitaProactiveFeedbackCommandHandler(_access, _repo, new FixedClock(Now));

        Assert.True(await handler.Handle(new RecordVitaProactiveFeedbackCommand(_user, evt.Id, C.Feedback.MuteTopic), default));
        Assert.Contains(C.StreakRisk, _repo.Preferences[_user].MutedTopics);

        var stranger = Guid.NewGuid();
        var otherAccess = Substitute.For<IPatientRepository>();
        otherAccess.GetByUserIdAsync(stranger, Arg.Any<CancellationToken>())
            .Returns(new PatientProfile { Id = Guid.NewGuid(), UserId = stranger, FirstName = "X", LastName = "Y", Status = "Activo" });
        var strangerHandler = new RecordVitaProactiveFeedbackCommandHandler(
            new VitaPatientAccess(otherAccess, Substitute.For<ILegalConsentService>(), new FixedClock(Now)), _repo, new FixedClock(Now));
        Assert.False(await strangerHandler.Handle(new RecordVitaProactiveFeedbackCommand(stranger, evt.Id, C.Feedback.Opened), default));
    }
}
