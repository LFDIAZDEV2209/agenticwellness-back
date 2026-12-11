namespace CoppAddresd.Domain.Entities.VitaProactive;

/// <summary>
/// Catálogo cerrado del corte 1 de Vita proactiva: disparadores T1–T5,
/// decisiones, motivos de supresión y tipos de feedback. Los disparadores
/// clínicos (adherencia, vitales fuera de rango, síntomas) no existen aquí
/// mientras AWA-167 no habilite revisión profesional.
/// </summary>
public static class VitaProactiveCatalog
{
    public const string PlanIdle = "plan_idle";
    public const string StreakRisk = "streak_risk";
    public const string MeasureDue = "measure_due";
    public const string CheckinWrap = "checkin_wrap";
    public const string WelcomeBack = "welcome_back";

    /// <summary>Disparadores del corte 1, de mayor a menor prioridad base.</summary>
    public static readonly IReadOnlyList<string> Triggers =
        [CheckinWrap, WelcomeBack, StreakRisk, PlanIdle, MeasureDue];

    public const string ChannelPush = "push";
    public const string ChannelChat = "chat";

    public static class Decisions
    {
        public const string Queued = "queued";
        public const string Evaluating = "evaluating";
        public const string Sent = "sent";
        public const string Blocked = "blocked";
        public const string Suppressed = "suppressed";
        public const string Failed = "failed";
    }

    /// <summary>Motivos de supresión, en el orden del presupuesto (design §3).</summary>
    public static class Reasons
    {
        public const string KillSwitch = "kill_switch";
        public const string TriggerDisabled = "trigger_disabled";
        public const string ChannelDisabled = "channel_disabled";
        public const string NoConsent = "no_consent";
        public const string QuietMode = "quiet_mode";
        public const string TopicMuted = "topic_muted";
        public const string QuietHours = "quiet_hours";
        public const string DailyCap = "daily_cap";
        public const string GlobalCap = "global_cap";
        public const string Dedup = "dedup";
        public const string NoInsist = "no_insist";
        public const string Cooldown = "cooldown";
        public const string MissingData = "missing_data";
        public const string Budget = "budget";
        public const string NotApplicable = "not_applicable";
        public const string DeliveryError = "delivery_error";
    }

    public static class Feedback
    {
        public const string Opened = "opened";
        public const string Replied = "replied";
        public const string Dismissed = "dismissed";
        public const string MuteTopic = "mute_topic";

        public static readonly IReadOnlyList<string> All = [Opened, Replied, Dismissed, MuteTopic];
    }

    /// <summary>Temas con dedup largo (7 días) en lugar de 48 h.</summary>
    public static bool HasLongDedup(string topic) => topic is MeasureDue or WelcomeBack;
}
