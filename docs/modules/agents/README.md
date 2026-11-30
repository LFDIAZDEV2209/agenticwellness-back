# Agentes

- [Integración de Vita](vita.md)

## Publicación de prompts

El backend valida ambos campos de instrucciones, `system_prompt` y `prompt`, antes de que una versión se publique:

| Operación | Punto de validación |
| --- | --- |
| `POST /api/v1/agents/versions/{versionId}/activate` | Antes de cualquier cambio de versión, incluida la solicitud repetida sobre una versión ya activa. |
| `POST /api/v1/agents/{id}/versions` | Antes de insertar la primera versión, que se activa automáticamente. Las versiones posteriores pueden guardarse como borradores y se validan al activarlas. |
| `PUT /api/v1/agents/{id}` | Antes de cambiar el estado del tipo a `Activo` cuando ya apunta a una versión publicada. |

Las reglas cubren diagnóstico, dosis, tratamiento, suplementos y decisiones autónomas de nutrición y ejercicio. Estas últimas corresponden a una persona o a un motor determinista. El filtro reconoce prohibiciones explícitas, explicaciones generales y referencias a planes ya definidos. Los campos ausentes o nulos siguen siendo compatibles con la configuración anterior del catálogo.

Un rechazo devuelve `422 application/problem+json` con `code: "policy_violation"`, los códigos únicos en `topics` y el detalle en `rules`. Cada regla incluye `code`, `field`, `messageEs` y `messageEn`. El contrato excluye fragmentos del prompt. La versión activa conserva su estado y el backend omite la sincronización con el servicio de IA.

Antes de responder, el backend registra `AgentPromptPolicyRejected` en `audit.activity_logs`, bajo `agents.agent_type_versions`. El evento conserva la versión intentada, el actor y los identificadores de solicitud y correlación. Los metadatos contienen la operación, el tipo de agente, los códigos de regla y la huella SHA-256 de cada campo de instrucciones presente. Si falla la escritura de auditoría, la API responde con un error interno y se mantiene bloqueada la publicación.

El validador estático usa reglas de texto en español e inglés. Reconoce solicitudes indirectas de diagnóstico, medicación y dosis, así como excepciones a prohibiciones. Una instrucción que solo deriva al profesional, ayuda a seguir el tratamiento que indicó o explica el plan que asignó puede publicarse. Su cobertura depende de las formulaciones reconocidas. El control de las respuestas generadas corresponde al runtime del servicio de IA.

### Barrido de versiones heredadas

`POST /api/v1/maintenance/sweep-published-agent-prompts` requiere `System.AdminSettings`. Evalúa hasta 100 versiones por petición. Incluye versiones marcadas activas y las referenciadas por el catálogo como activas. La respuesta contiene `scanned`, `findings` (IDs de tipo y versión y reglas infringidas) y `nextCursor`. Pasar el cursor devuelto como `?afterVersionId=<nextCursor>` hasta que devuelva `null`.

Cada hallazgo queda marcado en `audit.activity_logs` con la operación `sweep_published_prompt` y el mismo contrato de privacidad de los rechazos de publicación. Repetir una página genera un nuevo registro de auditoría por hallazgo. La marca permite identificar qué versiones corregir y reemplazar. El barrido conserva el estado del catálogo y las configuraciones ya cargadas en IA. Si el servicio de IA solicita una resincronización tras un 404 de chat, el backend aplica la política antes de reenviar la versión activa y bloquea el reenvío si falla.
