namespace CoppAddresd.Domain.Entities.VitaProactive;

/// <summary>
/// Preferencias y opt-in del paciente para que Vita le escriba primero
/// (<c>app.vita_proactive_preferences</c>, una fila por usuario). Sin fila, o
/// con <see cref="ConsentedAt"/> nulo, el backend no envía ningún proactivo:
/// el opt-in nunca se presume.
/// </summary>
public class VitaProactivePreference
{
    /// <summary>Usuario de <c>auth.users</c> (PK): las preferencias son de la cuenta.</summary>
    public Guid UserId { get; set; }

    /// <summary>Interruptor maestro «Vita puede escribirme primero».</summary>
    public bool Enabled { get; set; }

    /// <summary>Opt-in por canal (jsonb). Un canal sin opt-in nunca se usa.</summary>
    public VitaProactiveChannels Channels { get; set; } = new();

    /// <summary>Tope diario elegido por el paciente (0..2). 0 equivale a no recibir proactivos.</summary>
    public short MaxPerDay { get; set; } = 2;

    /// <summary>Inicio del silencio nocturno local (por defecto 21:30).</summary>
    public TimeOnly QuietStart { get; set; } = new(21, 30);

    /// <summary>Fin del silencio nocturno local (por defecto 08:00).</summary>
    public TimeOnly QuietEnd { get; set; } = new(8, 0);

    /// <summary>Modo tranquilo: no se envía nada hasta esta fecha UTC (null = inactivo).</summary>
    public DateTime? QuietModeUntil { get; set; }

    /// <summary>Temas silenciados con «No más de esto» (text[]); permanentes hasta reactivar.</summary>
    public List<string> MutedTopics { get; set; } = [];

    /// <summary>Versión del texto de consentimiento aceptado (null = sin opt-in).</summary>
    public string? ConsentVersion { get; set; }

    /// <summary>Fecha UTC del opt-in (null = sin opt-in).</summary>
    public DateTime? ConsentedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>Opt-in por canal del proactivo. Voz y WhatsApp quedan fuera del corte 1, pero se guardan.</summary>
public class VitaProactiveChannels
{
    public bool Push { get; set; }
    public bool Chat { get; set; }
    public bool Whatsapp { get; set; }
    public bool Voice { get; set; }
}
