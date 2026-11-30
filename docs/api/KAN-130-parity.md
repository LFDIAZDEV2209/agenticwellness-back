# KAN-130 · Auditoría de paridad antes de implementar

Base auditada: `5251db1b`, también `origin/dev` local al iniciar. Ya incluye
el contrato de KAN-130 de `69dc779f`. El brief indica la base histórica
`47740586`.

Fuente: `agentic-wellness-devkit/openapi.yaml` y su referencia ejecutable
`mock-server/server.js`, leídos de `~/Downloads/agentic-wellness-devkit.zip`
(SHA-256 `9fe23c8568c7d85fd671b094d8d7f0e3c0f911f5b9f54f1ff6b2d61551908734`).
El YAML original no estaba versionado en el backend. Se contrastaron sus
14 operaciones con las acciones MVC, políticas y DTO de la rama.

| Kit v5.2 | Paridad | Controlador y ruta real | Evidencia o diferencia |
| --- | --- | --- | --- |
| GET /v1/people | No | Sin ruta canónica. `PatientsController` · GET /api/v1/patients | Listado del demo fuera del alcance de Jira. ERP ya tiene directorio paginado y con alcance. El mock devuelve una colección global con peso inicial y meta. |
| POST /v1/people | Sí | `Motor365Controller.UpsertPerson` · POST /v1/people | 201/200 con `id` y `status`. UUID vinculado a un paciente, versión e idempotencia. Reloj y consentimientos del servidor. |
| GET /v1/people/{id} | Sí | `Motor365Controller.GetPerson` · GET /v1/people/{id} | Devuelve perfil del motor, estado y registros con alcance. |
| PUT /v1/people/{id} | Sí | `Motor365Controller.UpdatePerson` · PUT /v1/people/{id} | Actualiza perfil y respuestas. Publica 404 para persona ausente. |
| GET /v1/people/{id}/plan | Parcial | `Motor365Controller.GetPlan` · GET /v1/people/{id}/plan | Plan anual sin menús, con 409 por compuerta o conflicto de versión. Solo se describe el primero. |
| GET /v1/people/{id}/plan/{day} | Parcial | `Motor365Controller.GetPlanDay` · GET /v1/people/{id}/plan/{day} | Menú, sesión y razones. Aplica calendario local y 422 en día futuro. Solo se describe uno de los dos códigos de conflicto. |
| PUT /v1/people/{id}/logs/{day} | Parcial | `Motor365Controller.CloseDay` · PUT /v1/people/{id}/logs/{day} | Cierre idempotente, recálculo y 422 en día futuro. Faltan los campos obligatorios del cierre en el esquema y el código `plan_locked` para cierres sujetos a compuerta. |
| GET /v1/people/{id}/events | Parcial | `Motor365Controller.GetEvents` · GET /v1/people/{id}/events | Bitácora de ajustes con alcance y compuerta. Solo se describe uno de los dos códigos de conflicto. |
| GET /v1/engine/params | Sí | `Motor365Controller.GetParameters` · GET /v1/engine/params | Valores vigentes y por defecto, con versiones. |
| PUT /v1/engine/params | Parcial | `Motor365Controller.UpdateParameters` · PUT /v1/engine/params | Escribe con rol ERP `Admin` o `clinical_admin` y auditoría. KAN-149 exige revisión para cambios de contenido. El OpenAPI describe solo `version_conflict` para 409. |
| GET /v1/catalog/foods | Parcial | `Motor365Controller.GetFoods` · GET /v1/catalog/foods | Devuelve catálogo. El 409 por revisión de contenido se describe como `version_conflict`. |
| GET /v1/catalog/exercises | Parcial | `Motor365Controller.GetExercises` · GET /v1/catalog/exercises | Devuelve catálogo. El 409 por revisión de contenido se describe como `version_conflict`. |
| GET /v1/audit | Sí | `Motor365Controller.GetAudit` · GET /v1/audit | Solo lectura paginada. ERP `Admin` o `Auditor`. |
| GET /v1/health | Sí | `Motor365Controller.Health` · GET /v1/health | Anónimo. Indica versión del motor y disponibilidad. |

El YAML del kit omite declarar el parámetro de ruta `id` en los cuatro
subrecursos. La publicación generada por el backend lo declara. El middleware
`Motor365Errors` ya entrega códigos estables y mensajes ES/EN. Swagger
publica JSON en `/swagger/motor365/swagger.json`. Falta un OpenAPI serializado
y versionado que pueda verificarse contra esa publicación.

## Rutas relacionadas

| Origen | Ruta | Estado en la base auditada |
| --- | --- | --- |
| `Motor365PlanController` | GET /api/v1/people/{personId}/plan, GET /api/v1/people/{personId}/plan/{day}, GET /api/v1/people/{personId}/plan/overview, GET /api/v1/people/{personId}/weekly-events, PUT /api/v1/people/{personId}/logs/{day} | Rutas de cliente con alcance. La app usa `me`. |
| `Motor365TimelineController` | GET /api/v1/program/erp/patients/{patientId}/motor-timeline, POST /api/v1/program/erp/patients/{patientId}/motor-timeline/export | Línea temporal de ERP de KAN-151. |
| `PilotAnalyticsController` | POST /api/v1/analytics/pilot/events/batch, GET /api/v1/analytics/pilot/summary | Fuera del kit. No está en `5251db1b` ni en la referencia local `origin/dev`. Las rutas están en `feat/KAN-177-analytics-v51` @ `ba2fe57a`. |
