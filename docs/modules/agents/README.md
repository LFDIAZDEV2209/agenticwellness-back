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

El validador estático usa reglas de texto en español e inglés. Su cobertura depende de las formulaciones reconocidas. El control de las respuestas generadas corresponde al runtime del servicio de IA. Las versiones existentes se evalúan cuando se vuelven a activar o al reactivar su tipo de agente.
