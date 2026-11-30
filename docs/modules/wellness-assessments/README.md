# Baterías progresivas de bienestar · KAN-166

La API entrega las siguientes preguntas, el avance de Inicio y los resultados de Perfil desde el mismo catálogo versionado. El módulo es opcional y solo usa la identidad del paciente autenticado. La generación del plan y el acceso al protocolo conservan sus reglas actuales. Cada cliente decide cuándo pedir un lote. El servidor calcula las preguntas pendientes sin invocar un proveedor de IA.

El catálogo v1 contiene siete baterías y 27 preguntas ES/EN. Los textos provisionales se redactaron a partir de los temas del anexo A v5.1. El prototipo `bateria-inicial-copp-adresd.html` sigue pendiente, igual que la validación editorial y clínica de los textos y equivalencias. Los cambios de contenido se publican como una nueva versión. [Contrato y estado del catálogo](https://diomedescerda.atlassian.net/browse/KAN-166?focusedCommentId=10490).

## API

Base `/api/v1/me/wellness-assessments`. Requiere JWT con audiencia `app` y perfil de paciente vinculado. La identidad se resuelve desde el JWT y las respuestas se sirven con `Cache-Control: no-store`.

| Método y ruta | Comportamiento |
| --- | --- |
| GET `/next?language=es&limit=3` | Devuelve hasta tres preguntas pendientes de la primera batería con preguntas disponibles, ordenadas por catálogo. El límite admite 1–3 y el idioma admite `es` y `en`. Devuelve un lote vacío durante la pausa o cuando no hay preguntas disponibles. |
| GET `/progress` | Devuelve `version`, `completedBatteries`, `totalBatteries`, `paused` y `showHomeCard`. Inicio puede ocultar la tarjeta al recibir `showHomeCard: false`. |
| GET `/results?language=en&version=1` | Devuelve el mismo progreso, las siete baterías y el resultado vigente de cada pregunta. Si se omite `version`, consulta la última versión del catálogo. |
| PUT `/answers/{questionId}` | Recibe `version`, `operationId`, `expectedRevision`, `value` y `channel` (`manual` o `ia`). Devuelve `revision`. |
| PUT `/pause` | Recibe `version` y `paused`. `true` pospone de forma persistente y `false` reanuda desde la primera pregunta pendiente. Ambos devuelven 204 y mantienen el avance. |

El tipo `yes_no` acepta `yes` y `no` en ambos idiomas. `text` acepta texto de hasta 500 caracteres. Para la primera respuesta se envía `expectedRevision: 0`. Para corregir se usa la revisión vigente y un nuevo UUID. Los reintentos con el mismo UUID y contenido devuelven la revisión original. Un UUID reutilizado con otros datos, una revisión vencida o una escritura a una pregunta de screening devuelve 409. El historial se conserva en la base y Perfil recibe la respuesta vigente.

```json
{
  "version": 1,
  "operationId": "39c3796d-5109-4165-81c6-ac4f4196b305",
  "expectedRevision": 0,
  "value": "yes",
  "channel": "ia"
}
```

## Relación con PAR-Q y NQS

El adaptador consulta el envío canónico más reciente de `app.screening`, por paciente, fecha de registro e ID de envío. Cada resultado reutilizado muestra el instrumento, la pregunta original y el envío. La corrección de esos resultados se hace en el screening. Mientras falte un valor en el último envío, se muestra `pending_screening`. El lote omite esa pregunta y puede avanzar por las baterías que tengan otras preguntas disponibles.

| Pregunta opcional | Referencia canónica |
| --- | --- |
| `chest-pain-activity` | PAR-Q (2) · `parq-chest-activity` |
| `bone-joint-condition` | PAR-Q (5) · `parq-bones` |
| `pregnancy-breastfeeding` | NQS (1) · `nqs-pregnancy` |

Medicaciones diarias y condiciones diagnosticadas tienen un alcance más amplio que los ítems específicos del screening. Las medidas actuales y las iniciales corresponden a momentos distintos. El catálogo provisional conserva esas preguntas y deja la posible reutilización de objetivo y meta de peso para la revisión de contenido.

## Persistencia e índices

La migración `AddWellnessAssessments` crea `wellness_assessment`. El seed usa `ON CONFLICT DO NOTHING` con claves de versión estables. Las respuestas propias, su canal y su historial viven en `answers`. El avance se calcula sobre la versión consultada usando las respuestas vigentes y el screening actual. Un cambio de versión mantiene el historial por versión y aplica sus propias referencias.

| Tabla e índice | Uso |
| --- | --- |
| `catalogs`, PK `(version)` | Selección de la última versión y consulta por versión. |
| `batteries`, PK `(version, id)`, único `(version, position)` | Orden de las baterías dentro de cada catálogo. |
| `questions`, PK `(version, id)`, únicos `(version, battery_id, position)` y `(version, screening_key)` | Orden por batería y una referencia por pregunta canónica en una versión. |
| `answers`, PK `(patient_id, operation_id)`, único `(patient_id, version, question_id, revision)` | Reintentos, consultas por paciente y revisión vigente. El índice `(version, question_id)` cubre la FK al catálogo. |
| `pauses`, PK `(patient_id, version)`, índice `(version)` | Pausa por paciente y catálogo. El índice secundario cubre la FK. |

Las lecturas usan una instantánea PostgreSQL para que las preguntas y el progreso de una respuesta HTTP coincidan ante escrituras concurrentes. Cada escritura de respuesta usa una sola sentencia condicional y las restricciones únicas deciden qué operación gana. La migración agrega tablas e índices sobre el schema nuevo. Su reversión borra el catálogo y los datos de las baterías, por lo que debe conservarse un respaldo si ya se guardaron respuestas.
