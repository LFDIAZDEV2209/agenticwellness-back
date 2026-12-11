using CoppAddresd.Domain.Entities.VitaProactive;

namespace CoppAddresd.Application.Features.VitaProactive;

/// <summary>
/// Configuración de Vita proactiva (sección <c>VitaProactive</c>). Kill switch
/// global <see cref="Enabled"/> (por defecto apagado), flags por disparador y
/// por canal, y el presupuesto de intervención del design (§3).
/// </summary>
public sealed class VitaProactiveSettings
{
    public const string SectionName = "VitaProactive";

    /// <summary>Kill switch global (<c>VitaProactive:Enabled</c>). Apagado = el job no evalúa ni envía.</summary>
    public bool Enabled { get; set; }

    /// <summary>Minutos entre evaluaciones completas de candidatos (por defecto 15).</summary>
    public int TickMinutes { get; set; } = 15;

    /// <summary>Segundos entre pasadas de la cola de eventos (check-in, regreso). Por defecto 60.</summary>
    public int QueuePollSeconds { get; set; } = 60;

    /// <summary>Máximo de candidatos evaluados por pasada.</summary>
    public int BatchSize { get; set; } = 500;

    /// <summary>Tope diario propio de proactivos (el paciente puede bajarlo a 0..2).</summary>
    public int MaxPerDay { get; set; } = 2;

    /// <summary>
    /// Tope global de notificaciones por día local (debe coincidir con
    /// <c>Program:Notifications:MaxPerDay</c> de <c>GamifiedNotificationService</c>).
    /// </summary>
    public int GlobalMaxPerDay { get; set; } = 6;

    /// <summary>Dedup por tema: horas mínimas entre dos envíos del mismo tema.</summary>
    public int DedupHours { get; set; } = 48;

    /// <summary>Dedup largo (días) para <c>measure_due</c> y <c>welcome_back</c>.</summary>
    public int LongDedupDays { get; set; } = 7;

    /// <summary>No insistir: horas tras un mensaje sin respuesta en las que no se envía otro.</summary>
    public int NoInsistHours { get; set; } = 4;

    /// <summary>Enfriamiento (días) de un tema tras dos envíos seguidos ignorados.</summary>
    public int IgnoredCooldownDays { get; set; } = 7;

    /// <summary>Versión vigente del texto de consentimiento proactivo.</summary>
    public string ConsentVersion { get; set; } = "vita-proactive-v1";

    /// <summary>Flag por disparador (<c>VitaProactive:Triggers:{trigger}</c>); ausente = activo.</summary>
    public Dictionary<string, bool> Triggers { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Flag por canal (<c>VitaProactive:Channels:{push|chat}</c>); ausente = activo.</summary>
    public Dictionary<string, bool> Channels { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Disparadores que pueden ir también por push. <c>streak_risk</c> queda
    /// fuera hasta que la app retire su recordatorio local (D6); <c>checkin_wrap</c>
    /// y <c>welcome_back</c> son de chat (el usuario está en la app).
    /// </summary>
    public List<string> PushTriggers { get; set; } = [VitaProactiveCatalog.PlanIdle, VitaProactiveCatalog.MeasureDue];

    public bool IsTriggerEnabled(string trigger) => !Triggers.TryGetValue(trigger, out var on) || on;

    public bool IsChannelEnabled(string channel) => !Channels.TryGetValue(channel, out var on) || on;
}
