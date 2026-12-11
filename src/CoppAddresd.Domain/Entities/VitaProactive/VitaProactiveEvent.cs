namespace CoppAddresd.Domain.Entities.VitaProactive;

/// <summary>
/// Rastro auditable de cada evaluación proactiva de Vita
/// (<c>app.vita_proactive_events</c>, AWA-170): disparador, tema, canal,
/// decisión, motivo, referencias a datos SIN valores clínicos y resultado
/// posterior (abierto, respondido, acción, silenciado). Retención 180 días.
/// </summary>
public class VitaProactiveEvent
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid PatientId { get; set; }

    /// <summary>Disparador del catálogo cerrado (<see cref="VitaProactiveCatalog.Triggers"/>).</summary>
    public string Trigger { get; set; } = default!;

    /// <summary>Tema silenciable; en el corte 1 coincide con el disparador.</summary>
    public string Topic { get; set; } = default!;

    /// <summary>Día local del paciente en que se evaluó (clave de dedup).</summary>
    public DateOnly LocalDate { get; set; }

    /// <summary><c>push</c> (push + chat) o <c>chat</c>; null mientras está en cola.</summary>
    public string? Channel { get; set; }

    /// <summary>queued | evaluating | sent | blocked | suppressed | failed.</summary>
    public string Decision { get; set; } = default!;

    /// <summary>Motivo de la decisión (p. ej. <c>quiet_hours</c>, <c>clinical_output</c>).</summary>
    public string? Reason { get; set; }

    /// <summary>Nombres de campo y <c>as_of</c> de los datos usados (jsonb); nunca valores clínicos.</summary>
    public string? DataRefs { get; set; }

    /// <summary>Id del mensaje inyectado en el hilo del ai-service.</summary>
    public string? MessageId { get; set; }

    public string? TemplateVersion { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? OpenedAt { get; set; }
    public DateTime? RepliedAt { get; set; }
    public DateTime? ActionAt { get; set; }

    /// <summary>Último feedback del paciente: opened | replied | dismissed | mute_topic.</summary>
    public string? Feedback { get; set; }
}
