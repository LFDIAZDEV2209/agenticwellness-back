# Auditoría de ejecuciones de agentes

El ERP obtiene metadatos de ejecución y puede correlacionar ejecuciones de un
mismo sujeto mediante `subjectPseudonym`. Ambas rutas exigen el permiso global
`Agents.Audit` en el JWT. El arranque de Auth siembra el permiso y el
`AdminSeeder` lo asigna a `Admin`. Las sesiones existentes necesitan un token
nuevo para recibir el permiso.

| Método y ruta | Respuesta |
| --- | --- |
| `GET /api/v1/agents/executions/audit` | `{ total, limit, offset, items }` |
| `GET /api/v1/agents/executions/audit/{executionId}` | El objeto de auditoría de la ejecución (UUID), o 404 si AI Service confirma que no existe |

La lista admite `agentTypeId`, `status` (`completado`, `error` o `ejecutando`),
`fromDate`, `toDate`, `limit` (20 por omisión, entre 1 y 100) y `offset`
(0 por omisión, como mínimo 0). El orden y la ventana por omisión vienen del
AI Service (fecha de creación descendente, últimos siete días). Ambas rutas
responden 401 sin sesión, 403 sin permiso y 503 con
`AGENT_EXECUTION_AUDIT_UNAVAILABLE` si falta una clave válida o falla la
consulta interna. Las respuestas de auditoría incluyen `Cache-Control: no-store`.

Lista y detalle usan una proyección cerrada. Incluye el UUID de la ejecución,
el tipo de agente (UUID o `base`), el UUID de la versión, el seudónimo, el
estado, las fechas, la latencia, los conteos de tokens y las puntuaciones.
Los estados ajenos al contrato se representan como `desconocido`. Se excluyen
el identificador del usuario y del hilo, el modelo, los errores, el contenido
de entrada y salida, los comentarios y el texto de evaluaciones y experiencias.
Cada petición hace una sola llamada al AI Service con el token de cancelación
de la solicitud. El cliente interno comparte el transporte del monitoreo.

Configurar `AiService__ExecutionAuditHmacKey` en el backend con un secreto
aleatorio de 32 bytes codificado en Base64. Mantener la misma clave en todas
las réplicas del entorno. El seudónimo usa HMAC-SHA-256 del identificador
recibido en UTF-8 y tiene formato `v1_<64 dígitos hexadecimales>`. Las ejecuciones
sin usuario tienen `subjectPseudonym: null`. Rotar la clave cambia los seudónimos
de todas las ejecuciones.

Las rutas de monitoreo `/api/v1/agents/executions` y
`/api/v1/agents/executions/{executionId}` siguen bajo `Agents.View` y
conservan su contrato con datos crudos. La pantalla de auditoría del ERP
debe consumir las rutas de este documento para obtener la proyección redactada.
