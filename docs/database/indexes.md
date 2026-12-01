# Índices — Registro

Reglas del proyecto (skill `database-indexes`). Cada índice creado en producción se registra aquí. Sin registro → no se crea.

## Identidad por correo

| Índice | Tabla | Columnas | Tipo | Uso | Impacto |
| --- | --- | --- | --- | --- | --- |
| `UX_Users_NormalizedEmail` | `auth."Users"` | `NormalizedEmail` | B-tree único parcial | Consulta por correo de Identity y unicidad para todas las aplicaciones | Sustituye `EmailIndex`. Los valores nulos quedan fuera. Cada escritura de correo paga el chequeo de unicidad. |

Antes de aplicar `EnforceUniqueNormalizedEmail`, ejecutar el
[inventario KAN-122](../../scripts/qa/kan-122-email-reconciliation-readonly.sql) con
datos autorizados y confirmar las claves con el normalizador de Auth.
Resolver candidatos y claves ausentes o desactualizadas antes del corte.
La migración se detiene si se repite una clave persistida. La creación
concurrente conserva el índice anterior hasta que el reemplazo esté válido.
Si queda un índice inválido después de un intento interrumpido, verificarlo
en `pg_index`, retirar ese índice con `DROP INDEX CONCURRENTLY` y reintentar.
Aplicar y revertir con un ejecutor sin transacción externa.

## Activación de membresía en demostración

| Índice | Tabla | Columnas | Tipo | Uso | Impacto |
| --- | --- | --- | --- | --- | --- |
| `PK_PaidActivations` | `auth."PaidActivations"` | `PaymentId` | B-tree único | Repetir confirmación conserva el pago original. Busca la redención y el reenvío por recibo. | Una entrada por pago simulado. |
| `IX_PaidActivations_LinkedUserId` | `auth."PaidActivations"` | `LinkedUserId` | B-tree | FK a la cuenta existente y reconciliación por usuario. | Se actualiza al vincular la cuenta. |
| `IX_PaidActivations_NextEmailAttemptAt` | `auth."PaidActivations"` | `NextEmailAttemptAt` | B-tree parcial no nulo | Lee los envíos vencidos ordenados por su siguiente intento. | Excluye los envíos finalizados. |
| `PK_PaidActivationEmailAttempts` | `auth."PaidActivationEmailAttempts"` | `PaymentId, EmailRevision, Attempt` | B-tree único | Deduplica el registro del resultado y consulta el último intento para la revisión vigente. El prefijo `PaymentId` cubre la FK y el historial. | Una entrada por resultado observado. |

## Generación de bienestar en demostración

| Índice | Tabla | Columnas | Tipo | Uso e impacto |
| --- | --- | --- | --- | --- |
| `ux_wellness_journey_payment_id` | `app.wellness_journey_generations` | `payment_id` | B-tree único | Deduplica el envío inicial y localiza la generación del pago. Cada alta comprueba unicidad. |
| `ix_wellness_journey_patient_id` | `app.wellness_journey_generations` | `patient_id` | B-tree | Localiza las filas de la FK del perfil durante el borrado. |
| `ix_wellness_journey_claimable` | `app.wellness_journey_generations` | `created_at, id` | B-tree parcial | Ordena los trabajos pendientes o reclamables tras vencer el lease. La fila sale del índice al terminar. |

## Registro

| Index                                               | Tabla                                 | Columnas                          | Tipo                                                             | Motivo                                                                                                                                                                             | Query que beneficia                                                        | Impacto esperado                                    | Costo potencial                                                   |
| --------------------------------------------------- | ------------------------------------- | --------------------------------- | ---------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------- | --------------------------------------------------- | ----------------------------------------------------------------- |
| `ix_activity_logs_occurred_at`                      | `audit.activity_logs`                 | `occurred_at`                     | B-tree                                                           | Filtros por rango temporal de actividad (reportería/consultas de auditoría)                                                                                                        | `WHERE occurred_at BETWEEN ...`                                            | Index scan en vez de seq scan sobre tabla creciente | Coste en cada INSERT del trigger (índice extra por fila auditada) |
| `ix_activity_logs_table_record`                     | `audit.activity_logs`                 | `(table_name, record_id)`         | B-tree compuesto (igualdad primero)                              | Trazabilidad de una fila concreta: "historial de la fila X de la tabla Y"                                                                                                          | `WHERE table_name = ? AND record_id = ? ORDER BY occurred_at`              | Lookup puntual sin seq scan                         | Coste en cada INSERT del trigger                                  |
| `ix_allergens_name`                                 | `app.allergens`                       | `name`                            | UNIQUE (constraint)                                              | Unicidad del alergeno del catálogo                                                                                                                                                 | `WHERE name = ?` (get-or-create)                                           | Lookup puntual por nombre                           | Coste de índice en inserts ocasionales del catálogo               |
| `ix_icd10_codes_code`                               | `app.icd10_codes`                     | `code`                            | UNIQUE (constraint)                                              | Unicidad del código ICD-10 del catálogo                                                                                                                                            | `WHERE code = ?` (get-or-create)                                           | Lookup puntual por código                           | Ídem                                                              |
| `ix_medications_name`                               | `app.medications`                     | `name`                            | UNIQUE (constraint)                                              | Unicidad del fármaco del catálogo                                                                                                                                                  | `WHERE name = ?` (get-or-create)                                           | Lookup puntual por nombre                           | Ídem                                                              |
| `ix_patient_diagnoses_icd10_code_id`                | `app.patient_diagnoses`               | `icd10_code_id`                   | B-tree                                                           | FK a catálogo (PG no indexa FKs solo)                                                                                                                                              | JOIN agregado `patient_diagnoses → icd10_codes`                            | Index scan en JOIN                                  | Coste de escritura por fila de diagnóstico                        |
| `ix_patient_medications_medication_id`              | `app.patient_medications`             | `medication_id`                   | B-tree                                                           | FK a catálogo                                                                                                                                                                      | JOIN agregado `patient_medications → medications`                          | Index scan en JOIN                                  | Coste de escritura por fila de medicamento                        |
| `IX_patient_allergies_allergen_id`                  | `app.patient_allergies`               | `allergen_id`                     | B-tree                                                           | FK a catálogo                                                                                                                                                                      | JOIN agregado `patient_allergies → allergens`                              | Index scan en JOIN                                  | Coste de escritura por fila de alergia                            |
| `ix_patient_allergies_patient_allergen`             | `app.patient_allergies`               | `(patient_id, allergen_id)`       | UNIQUE (constraint)                                              | Un paciente no repite el mismo alergeno                                                                                                                                            | `WHERE patient_id = ? AND allergen_id = ?`                                 | Lookup puntual                                      | Coste de escritura por alergia                                    |
| `ix_unit_of_measures_code`                          | `app.unit_of_measures`                | `code`                            | UNIQUE (constraint)                                              | Unicidad de la unidad del catálogo de mediciones                                                                                                                                   | `WHERE code = ?` (get-or-create del seeder)                                | Lookup puntual por código                           | Coste de índice en inserts ocasionales del catálogo               |
| `ix_measurement_metrics_code`                       | `app.measurement_metrics`             | `code`                            | UNIQUE (constraint)                                              | Unicidad de la métrica clínica del catálogo                                                                                                                                        | `WHERE code = ?` (get-or-create del seeder)                                | Lookup puntual por código                           | Ídem                                                              |
| `ix_measurement_metrics_default_unit_id`            | `app.measurement_metrics`             | `default_unit_id`                 | B-tree                                                           | FK a catálogo (PG no indexa FKs solo)                                                                                                                                              | JOIN agregado `measurement_metrics → unit_of_measures`                     | Index scan en JOIN                                  | Coste de escritura por métrica                                    |
| `ix_measurement_reference_ranges_metric_id`         | `app.measurement_reference_ranges`    | `metric_id`                       | B-tree                                                           | FK a catálogo; lookup de rangos de una métrica                                                                                                                                     | `WHERE metric_id = ?` (resolución de rango por edad/género)                | Lookup puntual por métrica                          | Coste de escritura por rango                                      |
| `ix_measurement_reference_ranges_unit_id`           | `app.measurement_reference_ranges`    | `unit_id`                         | B-tree                                                           | FK a catálogo                                                                                                                                                                      | JOIN agregado `measurement_reference_ranges → unit_of_measures`            | Index scan en JOIN                                  | Coste de escritura por rango                                      |
| `ix_encounters_patient_id`                          | `app.encounters`                      | `patient_id`                      | B-tree                                                           | FK; historial de consultas de un paciente                                                                                                                                          | `WHERE patient_id = ? ORDER BY started_at DESC`                            | Lookup puntual por paciente                         | Coste de escritura por encounter                                  |
| `ix_encounters_professional_id`                     | `app.encounters`                      | `professional_id`                 | B-tree                                                           | FK; agenda del profesional                                                                                                                                                         | `WHERE professional_id = ? AND started_at >= ?`                            | Index scan en JOIN                                  | Coste de escritura por encounter                                  |
| `ix_encounters_status`                              | `app.encounters`                      | `status`                          | B-tree                                                           | Filtro por estado de consulta                                                                                                                                                      | `WHERE status = 'in_progress'` (consultas activas)                         | Index scan sobre conjunto pequeño                   | Coste de escritura por encounter                                  |
| `ix_encounters_type`                                | `app.encounters`                      | `type`                            | B-tree                                                           | Filtro por tipo de consulta                                                                                                                                                        | `WHERE type = 'consulta_periodica'`                                        | Index scan sobre conjunto pequeño                   | Coste de escritura por encounter                                  |
| `ix_clinical_measurements_patient_id`               | `app.clinical_measurements`           | `patient_id`                      | B-tree                                                           | FK; serie temporal de un paciente                                                                                                                                                  | `WHERE patient_id = ?`                                                     | Lookup puntual por paciente                         | Coste de escritura por medición                                   |
| `ix_clinical_measurements_metric_id`                | `app.clinical_measurements`           | `metric_id`                       | B-tree                                                           | FK a catálogo; evolución de una métrica                                                                                                                                            | `WHERE metric_id = ?` (análisis por tipo de medición)                      | Index scan en JOIN                                  | Coste de escritura por medición                                   |
| `ix_clinical_measurements_encounter_id`             | `app.clinical_measurements`           | `encounter_id`                    | B-tree                                                           | FK a encounters (nullable, monitoreo autónomo)                                                                                                                                     | JOIN agregado `clinical_measurements → encounters`                         | Index scan en JOIN                                  | Coste de escritura por medición                                   |
| `ix_clinical_measurements_patient_observed`         | `app.clinical_measurements`           | `(patient_id, observed_at DESC)`  | B-tree compuesto (igualdad primero + orden descendente)          | "Último valor por métrica" y tendencias por paciente ordenadas por fecha de observación                                                                                            | `WHERE patient_id = ? AND metric_id = ? ORDER BY observed_at DESC LIMIT 1` | Lookup puntual + top-1 sin sort                     | Coste de escritura por medición (índice compuesto)                |
| `ix_health_test_instruments_code`                   | `app.health_test_instruments`         | `code`                            | UNIQUE (constraint)                                              | Unicidad del código de instrumento                                                                                                                                                 | `WHERE code = ?` (get-or-create del seed)                                  | Lookup puntual por código                           | Coste de índice en inserts ocasionales del catálogo               |
| `ix_health_test_instruments_category`               | `app.health_test_instruments`         | `category`                        | B-tree                                                           | Filtro por categoría en el ERP                                                                                                                                                     | `WHERE category = ?` (catálogo por tipo de test)                           | Index scan sobre subconjunto                        | Coste de escritura por instrumento                                |
| `ix_health_test_instruments_is_active`              | `app.health_test_instruments`         | `is_active`                       | B-tree                                                           | Catálogo de instrumentos activos                                                                                                                                                   | `WHERE is_active = true`                                                   | Index scan pequeño                                  | Coste de escritura por instrumento                                |
| `ix_health_test_versions_instrument_id`             | `app.health_test_versions`            | `instrument_id`                   | B-tree                                                           | FK; versiones de un instrumento                                                                                                                                                    | `WHERE instrument_id = ?`                                                  | Lookup puntual por instrumento                      | Coste de escritura por versión                                    |
| `ix_health_test_versions_instrument_number`         | `app.health_test_versions`            | `(instrument_id, version_number)` | UNIQUE (constraint)                                              | Un instrumento no repite número de versión                                                                                                                                         | `WHERE instrument_id = ? AND version_number = ?`                           | Lookup puntual                                      | Coste de escritura por versión                                    |
| `ix_health_test_versions_instrument_current`        | `app.health_test_versions`            | `(instrument_id, is_current)`     | B-tree compuesto                                                 | "Versión activa por defecto" al asignar                                                                                                                                            | `WHERE instrument_id = ? AND is_current = true`                            | Lookup puntual sin sort                             | Coste de escritura por versión                                    |
| `ix_health_test_versions_status`                    | `app.health_test_versions`            | `status`                          | B-tree                                                           | Filtro por estado (draft/active/retired)                                                                                                                                           | `WHERE status = 'active'`                                                  | Index scan pequeño                                  | Coste de escritura por versión                                    |
| `ix_health_test_questions_version_id`               | `app.health_test_questions`           | `version_id`                      | B-tree                                                           | FK; preguntas de una versión                                                                                                                                                       | `WHERE version_id = ? ORDER BY sort_order`                                 | Lookup puntual por versión                          | Coste de escritura por pregunta                                   |
| `ix_health_test_questions_version_code`             | `app.health_test_questions`           | `(version_id, code)`              | UNIQUE (constraint)                                              | Código estable de pregunta dentro de una versión                                                                                                                                   | `WHERE version_id = ? AND code = ?`                                        | Lookup puntual                                      | Coste de escritura por pregunta                                   |
| `ix_health_test_answer_options_question_id`         | `app.health_test_answer_options`      | `question_id`                     | B-tree                                                           | FK; opciones de una pregunta                                                                                                                                                       | `WHERE question_id = ? ORDER BY sort_order`                                | Lookup puntual por pregunta                         | Coste de escritura por opción                                     |
| `ix_health_test_score_ranges_version_id`            | `app.health_test_score_ranges`        | `version_id`                      | B-tree                                                           | FK; rangos de interpretación de una versión                                                                                                                                        | `WHERE version_id = ? AND min_value <= ? AND max_value >= ?`               | Lookup puntual por versión                          | Coste de escritura por rango                                      |
| `ix_health_test_batteries_code`                     | `app.health_test_batteries`           | `code`                            | UNIQUE (constraint)                                              | Unicidad del código de batería                                                                                                                                                     | `WHERE code = ?` (get-or-create del seed)                                  | Lookup puntual por código                           | Coste de índice en inserts ocasionales del catálogo               |
| `ix_health_test_batteries_is_active`                | `app.health_test_batteries`           | `is_active`                       | B-tree                                                           | Catálogo de baterías activas                                                                                                                                                       | `WHERE is_active = true`                                                   | Index scan pequeño                                  | Coste de escritura por batería                                    |
| `ix_health_test_battery_items_battery_id`           | `app.health_test_battery_items`       | `battery_id`                      | B-tree                                                           | FK; ítems de una batería                                                                                                                                                           | `WHERE battery_id = ? ORDER BY sort_order`                                 | Lookup puntual por batería                          | Coste de escritura por ítem                                       |
| `ix_health_test_battery_items_instrument_id`        | `app.health_test_battery_items`       | `instrument_id`                   | B-tree                                                           | FK a instrumento                                                                                                                                                                   | JOIN `battery_items → instruments`                                         | Index scan en JOIN                                  | Coste de escritura por ítem                                       |
| `ix_health_test_battery_items_battery_instrument`   | `app.health_test_battery_items`       | `(battery_id, instrument_id)`     | B-tree compuesto                                                 | Un instrumento no se repite en una batería (revisión manual de duplicados)                                                                                                         | `WHERE battery_id = ? AND instrument_id = ?`                               | Lookup puntual                                      | Coste de escritura por ítem                                       |
| `ix_health_test_battery_assignments_patient_id`     | `app.health_test_battery_assignments` | `patient_id`                      | B-tree                                                           | FK; baterías asignadas a un paciente                                                                                                                                               | `WHERE patient_id = ?`                                                     | Lookup puntual por paciente                         | Coste de escritura por asignación                                 |
| `ix_health_test_battery_assignments_patient_status` | `app.health_test_battery_assignments` | `(patient_id, status)`            | B-tree compuesto                                                 | Baterías pendientes de un paciente (mobile)                                                                                                                                        | `WHERE patient_id = ? AND status = 'pending'`                              | Lookup puntual                                      | Coste de escritura por asignación                                 |
| `ix_health_test_battery_assignments_battery_id`     | `app.health_test_battery_assignments` | `battery_id`                      | B-tree                                                           | FK a batería                                                                                                                                                                       | JOIN agregado `battery_assignments → batteries`                            | Index scan en JOIN                                  | Coste de escritura por asignación                                 |
| `ix_health_test_assignments_patient_id`             | `app.health_test_assignments`         | `patient_id`                      | B-tree                                                           | FK; todos los tests de un paciente                                                                                                                                                 | `WHERE patient_id = ?`                                                     | Lookup puntual por paciente                         | Coste de escritura por asignación                                 |
| `ix_health_test_assignments_patient_status`         | `app.health_test_assignments`         | `(patient_id, status)`            | B-tree compuesto                                                 | "Mis tests pendientes" (mobile) y pendientes del ERP                                                                                                                               | `WHERE patient_id = ? AND status IN ('pending','in_progress')`             | Lookup puntual                                      | Coste de escritura por asignación                                 |
| `ix_health_test_assignments_version_id`             | `app.health_test_assignments`         | `version_id`                      | B-tree                                                           | FK a versión                                                                                                                                                                       | JOIN `assignments → versions`                                              | Index scan en JOIN                                  | Coste de escritura por asignación                                 |
| `ix_health_test_assignments_battery_assignment_id`  | `app.health_test_assignments`         | `battery_assignment_id`           | B-tree                                                           | FK opcional a batería asignada                                                                                                                                                     | JOIN `assignments → battery_assignments`                                   | Index scan en JOIN                                  | Coste de escritura por asignación                                 |
| `ix_health_test_assignments_status_due`             | `app.health_test_assignments`         | `(status, due_date)`              | B-tree compuesto (igualdad + rango)                              | Expiración automática de pendientes y listado por vencimiento                                                                                                                      | `WHERE status = 'pending' AND due_date < now()`                            | Index scan sobre pendientes                         | Coste de escritura por asignación                                 |
| `ix_health_test_evaluations_assignment_id`          | `app.health_test_evaluations`         | `assignment_id`                   | B-tree                                                           | FK; evaluaciones de una asignación                                                                                                                                                 | `WHERE assignment_id = ?`                                                  | Lookup puntual                                      | Coste de escritura por evaluación                                 |
| `ix_health_test_evaluations_patient_status`         | `app.health_test_evaluations`         | `(patient_id, status)`            | B-tree compuesto                                                 | Evaluaciones activas de un paciente                                                                                                                                                | `WHERE patient_id = ? AND status = 'completed'`                            | Lookup puntual                                      | Coste de escritura por evaluación                                 |
| `ix_health_test_evaluations_patient_completed`      | `app.health_test_evaluations`         | `(patient_id, completed_at)`      | B-tree compuesto (igualdad + orden)                              | Historial/evolución de un paciente ordenado por fecha                                                                                                                              | `WHERE patient_id = ? ORDER BY completed_at DESC`                          | Lookup puntual + sort desde índice                  | Coste de escritura por evaluación                                 |
| `ix_health_test_evaluations_version_id`             | `app.health_test_evaluations`         | `version_id`                      | B-tree                                                           | FK a versión; cobertura por test                                                                                                                                                   | `WHERE version_id = ?` (agregado cobertura)                                | Index scan en JOIN                                  | Coste de escritura por evaluación                                 |
| `ix_health_test_responses_evaluation_id`            | `app.health_test_responses`           | `evaluation_id`                   | B-tree                                                           | FK; respuestas de una evaluación                                                                                                                                                   | `WHERE evaluation_id = ?`                                                  | Lookup puntual                                      | Coste de escritura por respuesta                                  |
| `ix_health_test_responses_evaluation_question`      | `app.health_test_responses`           | `(evaluation_id, question_id)`    | B-tree compuesto                                                 | Una pregunta no se responde dos veces por evaluación (revisión de duplicados)                                                                                                      | `WHERE evaluation_id = ? AND question_id = ?`                              | Lookup puntual                                      | Coste de escritura por respuesta                                  |
| `ix_health_test_results_evaluation_id`              | `app.health_test_results`             | `evaluation_id`                   | B-tree                                                           | FK; resultados de una evaluación                                                                                                                                                   | `WHERE evaluation_id = ?`                                                  | Lookup puntual                                      | Coste de escritura por resultado                                  |
| `ix_health_test_results_evaluation_code`            | `app.health_test_results`             | `(evaluation_id, code)`           | B-tree compuesto                                                 | Un resultado no se duplica por código en la misma evaluación                                                                                                                       | `WHERE evaluation_id = ? AND code = ?`                                     | Lookup puntual                                      | Coste de escritura por resultado                                  |
| `ix_health_test_results_type_severity`              | `app.health_test_results`             | `(result_type, severity)`         | B-tree compuesto (migración `AddHealthTestResultsSeverityIndex`) | Agregación del dashboard por severidad (highRisk) — con 800k resultados la query sin índice hacía Parallel Seq Scan (121ms); con este índice Index Only Scan (63ms, 16x menos I/O) | `WHERE result_type = 'score' AND severity IN (...) GROUP BY severity`      | Index Only Scan paralelo                            | Coste de escritura por resultado (índice adicional)               |
| `ix_health_test_indicator_defs_code`                | `app.health_test_indicator_defs`      | `code`                            | UNIQUE (constraint)                                              | Unicidad del código de indicador                                                                                                                                                   | `WHERE code = ?`                                                           | Lookup puntual                                      | Coste de escritura por definición                                 |
| `ix_health_test_indicator_defs_is_active`           | `app.health_test_indicator_defs`      | `is_active`                       | B-tree                                                           | Indicadores activos                                                                                                                                                                | `WHERE is_active = true`                                                   | Index scan pequeño                                  | Coste de escritura por definición                                 |
| `ix_health_test_alert_rules_code`                   | `app.health_test_alert_rules`         | `code`                            | UNIQUE (constraint)                                              | Unicidad del código de regla de alerta                                                                                                                                             | `WHERE code = ?`                                                           | Lookup puntual                                      | Coste de escritura por regla                                      |
| `ix_health_test_alert_rules_is_active`              | `app.health_test_alert_rules`         | `is_active`                       | B-tree                                                           | Reglas activas a evaluar tras cada evaluación                                                                                                                                      | `WHERE is_active = true`                                                   | Index scan pequeño                                  | Coste de escritura por regla                                      |
| `ix_health_test_alerts_patient_id`                  | `app.health_test_alerts`              | `patient_id`                      | B-tree                                                           | FK; alertas de un paciente                                                                                                                                                         | `WHERE patient_id = ?`                                                     | Lookup puntual                                      | Coste de escritura por alerta                                     |
| `ix_health_test_alerts_status_severity`             | `app.health_test_alerts`              | `(status, severity)`              | B-tree compuesto                                                 | Bandeja de alertas activas ordenada por severidad (ERP)                                                                                                                            | `WHERE status = 'active' ORDER BY severity DESC`                           | Index scan sobre activas                            | Coste de escritura por alerta                                     |
| `ix_health_test_alerts_result_rule`                 | `app.health_test_alerts`              | `(result_id, rule_id)`            | B-tree compuesto                                                 | Deduplicación: una regla → a lo sumo una alerta por resultado                                                                                                                      | `WHERE result_id = ? AND rule_id = ?`                                      | Lookup puntual de dedup                             | Coste de escritura por alerta                                     |
| `ix_health_test_comments_patient_id`                | `app.health_test_comments`            | `patient_id`                      | B-tree                                                           | FK; historial de comentarios de un paciente                                                                                                                                        | `WHERE patient_id = ?`                                                     | Lookup puntual                                      | Coste de escritura por comentario                                 |
| `ix_health_test_comments_evaluation_id`             | `app.health_test_comments`            | `evaluation_id`                   | B-tree                                                           | FK; comentarios de una evaluación                                                                                                                                                  | `WHERE evaluation_id = ?`                                                  | Lookup puntual                                      | Coste de escritura por comentario                                 |
| `ix_patient_profiles_city_id`                       | `app.patient_profiles`                | `city_id`                         | B-tree (migración `AddHealthTestGeoRollups`)                     | FK geográfica sin índice (PG no indexa FKs); filtros geo del dashboard (stats por estado/ciudad, mapa, master)                                                                      | `JOIN cities/states WHERE state.code = ?` / `WHERE city_id = ?`            | Index scan en el CTE de zona del dashboard          | Coste de escritura por perfil de paciente                         |
| `ix_patient_profiles_state_id`                      | `app.patient_profiles`                | `state_id`                        | B-tree (migración `AddHealthTestGeoRollups`)                     | FK geográfica; rutas directas por estado sin pasar por cities                                                                                                                      | `WHERE state_id = ?` (consultas geo)                                       | Index scan en JOIN                                  | Coste de escritura por perfil de paciente                         |
| `ix_health_test_geo_rollups_state_code`             | `app.health_test_geo_rollups`         | `state_code`                      | B-tree (migración `AddHealthTestGeoRollups`)                     | Lecturas agrupadas por estado del rollup snapshot del mapa                                                                                                                         | `GROUP BY state_code` (derivado en memoria desde la lectura)               | Index scan parcial (rollup ~#ciudades)              | Mínimo (tabla pequeña)                                            |

_Índices de catálogos y FKs creados con la migración `NormalizeClinicalCatalogs`._
_Los índices únicos de catálogo también sirven de índice a las FK (un lookup por `name`/`code`)._
_Los compuestos `(patient_id, ...)` existentes cubren las queries por paciente._
_Índices del módulo de mediciones clínicas creados con la migración `AddClinicalMeasurements` (catálogos + encounters + clinical_measurements)._
_Índices del módulo de tests de salud creados con la migración `AddHealthTestsModule` (16 tablas en `app.`). Los compuestos `(patient_id, status)` cubren "mis tests/evaluaciones"; `(status, due_date)` cubre la expiración de pendientes; `(result_id, rule_id)` cubre la deduplicación de alertas._

_La migración `AddHealthTestGeoRollups` (2026-09-15) crea `ix_patient_profiles_city_id`/`ix_patient_profiles_state_id` y elimina los índices manuales equivalentes `IX_patient_profiles_city_id`/`IX_patient_profiles_state_id` (creados por SQL directo, fuera del modelo) para dejar un solo índice por columna bajo la convención `ix_*`. No se añadió un índice `(severity, result_type)` en `health_test_results`: sería redundante con `ix_health_test_results_type_severity` — con igualdad en ambas columnas el orden B-tree es irrelevante._

_(Registros creados con la migración `InitialAuditSchema`; se documentarán más índices conforme existan tablas de negocio y queries reales. GIN sobre `jsonb` descartado por ahora: sin queries de filtrado por contenido.)_

## Nutrición: outbox y revisión clínica

Migración `20261103214607_AddNutritionReviewWorkflowAndEmergencyContacts`:

| Índice | Tabla | Columnas / tipo | Uso | Costo |
|---|---|---|---|---|
| `uq_nutrition_plans_generation_key` | `app.nutrition_plans` | `generation_key`, B-tree único (null permitido) | Reserva idempotente de un borrador por paciente/ciclo entre réplicas | Una entrada por plan generado; las plantillas/manuales no reservan ciclo |
| `ix_nutrition_plans_generation_queue` | `app.nutrition_plans` | `generation_status, generation_next_attempt_at`, B-tree | Consumo acotado de trabajo pendiente y reintentos | Escritura al reclamar/finalizar un intento |
| `ix_nutrition_plan_review_events_plan_time` | `app.nutrition_plan_review_events` | `plan_id, occurred_at`, B-tree | Historial de decisiones por plan, ordenado y limitado a200eventos | Una inserción por decisión/modificación; no duplica índices de FK |

Se reutilizan los índices de paciente en baterías, asignaciones y planes.
La revisión optimista usa `nutrition_plans.revision` como token; no necesita
un índice adicional porque la actualización se dirige por la PK.

## Recordatorio de reglas

- FKs: índice obligatorio (PostgreSQL no lo crea solo).
- Orden de columnas: igualdad (`=`) primero, luego rango/orden.
- Tablas de alto INSERT: evaluar costo de escritura de cada índice extra.
- Validación con `EXPLAIN (ANALYZE, BUFFERS)` antes/después.
- Producción: `CREATE INDEX CONCURRENTLY` (no bloquea) — fuera de transacción (skill `migrations`).
- Evitar índices redundantes cubiertos por un compuesto.

## Asignación del programa post-tests (paquete 1)

| Índice | Tabla app | Columnas | Tipo | Motivo / consulta | Impacto esperado | Costo potencial |
|---|---|---|---|---|---|---|
| uq_program_conditions_code | program_conditions | code | UNIQUE B-tree (clave alternativa) | DML idempotente y FK de reglas por código | Resolución única | Una entrada por condición |
| ix_program_assignment_rules_code | program_assignment_rules | code | UNIQUE B-tree | Seed idempotente, trazabilidad y desempate | Código estable | Una entrada por regla |
| ix_program_assignment_rules_condition_code | program_assignment_rules | condition_code | B-tree | FK y reglas por condición | Evita escaneo al validar referencias | Una entrada por regla |
| uq_program_assignment_recommendations_enrollment | program_assignment_recommendations | enrollment_id WHERE state <> 'dismissed' | UNIQUE parcial B-tree | Una recomendación no desestimada por inscripción | Idempotencia concurrente | Escritura al cambiar state |
| ix_program_assignment_recommendations_enrollment_patient | program_assignment_recommendations | enrollment_id, patient_id | B-tree | FK compuesta y consulta por inscripción/paciente; incluye historial desestimado | Protege consistencia sin escanear historial | Una entrada por recomendación |
| ix_program_assignment_recommendations_patient_id | program_assignment_recommendations | patient_id | B-tree | FK y ficha por paciente | Búsqueda acotada | Una entrada por recomendación |
| ix_program_assignment_recommendations_state_created_at | program_assignment_recommendations | state, created_at | B-tree | Cola por estado/antigüedad y fallback | Lectura ordenada y por rango | Una entrada por recomendación |

Los índices se crean sobre tablas nuevas vacías dentro de la transacción de la
migración. No se añade GIN: el motor leerá el pequeño catálogo, sin consultas
masivas por rutas JSON. La cola y su EXPLAIN se validarán al implementar el paquete 2.

## Recuperación y avisos de asignación (paquete 3)

| Índice | Tabla app | Columnas | Tipo | Motivo / consulta | Impacto esperado | Costo potencial |
|---|---|---|---|---|---|---|
| PK_program_assignment_recoveries | program_assignment_recoveries | battery_assignment_id | PK B-tree | FK y claim/backoff por batería; NOT EXISTS del reconciliador | Un intento coordinado por batería | Escritura por reintento |
| uq_program_assignment_notices_rec_user_kind | program_assignment_notices | recommendation_id,user_id,kind | UNIQUE B-tree | Dedupe transaccional y FK por recomendación | Sin avisos duplicados por apply/replay | Una entrada por destinatario |
| ix_program_assignment_notices_user_created | program_assignment_notices | user_id,created_at | B-tree | Inbox del destinatario ordenado | Paginación por usuario | Una entrada por aviso |
| ix_program_assignment_notices_pending | program_assignment_notices | next_attempt_at WHERE delivered_at IS NULL | B-tree parcial | Lote pendiente y reintentos de entrega | Solo subconjunto no entregado | Actualización por intento/confirmación |

Se crean en tablas nuevas vacías. La cola usa los índices previos state/created_at
y las claves de perfil/paciente; severidad JSON y días de espera son derivados
al ordenar antes de paginar. No se añade GIN ni rollup de dashboard. Recoveries
se busca por PK de batería; no se añade índice redundante de next_attempt_at.

## Prescripción nutricional (grupos 1–2)

| Índice | Tabla app | Columnas | Tipo | Motivo / consulta | Impacto esperado | Costo potencial |
|---|---|---|---|---|---|---|
| PK_nutrition_food_items | nutrition_food_items | id | PK B-tree | Código estable y FK de ítems; catálogo de 35 filas | Búsqueda por código | Una entrada por alimento |
| PK_nutrition_prescriptions | nutrition_prescriptions | id | PK B-tree | Detalle por versión | Lookup puntual | Una entrada por versión |
| ix_nutrition_prescriptions_patient_state_validity | nutrition_prescriptions | patient_id,state,start_date,end_date | B-tree | Versiones del paciente y futura lectura por estado/vigencia | Acota paciente; evita índice FK redundante | Una entrada por versión |
| ix_nutrition_prescriptions_state_end | nutrition_prescriptions | state,end_date | B-tree | Futura bandeja de aprobados próximos a renovar | Acota estado y vencimiento | Actualiza al transicionar |
| uq_nutrition_prescriptions_cycle_version | nutrition_prescriptions | cycle_id,version | UNIQUE B-tree | Versiones sin duplicados por ciclo | Evita revisiones duplicadas | Una entrada por versión |
| uq_nutrition_prescriptions_published_cycle | nutrition_prescriptions | cycle_id WHERE is_published=TRUE | UNIQUE B-tree parcial | Una versión publicada por ciclo; conserva aprobaciones históricas | Integridad bajo concurrencia | Una entrada por ciclo publicado |
| PK_nutrition_prescription_meals | nutrition_prescription_meals | id | PK B-tree | Detalle de comida | Lookup y FK de ítems | Una entrada por comida |
| uq_nutrition_meals_prescription_day_type | nutrition_prescription_meals | prescription_id,day_number,meal_type | UNIQUE B-tree | Carga del agregado y cuatro comidas sin duplicados por día | Cubre FK de prescripción | Hasta 120 entradas por versión |
| PK_nutrition_prescription_items | nutrition_prescription_items | id | PK B-tree | Identidad del ítem editable | Lookup puntual | Una entrada por ítem |
| ix_nutrition_items_meal_order | nutrition_prescription_items | meal_id,sort_order | B-tree | Carga ordenada de ítems por comida | Cubre FK de comida | Una entrada por ítem |
| ix_nutrition_items_food | nutrition_prescription_items | food_item_id | B-tree | FK del catálogo y control de referencias | Búsqueda de referencias | Una entrada por ítem |

Son tablas nuevas vacías: los índices se crean transaccionalmente, sin requerir
CONCURRENTLY sobre datos legacy. La integración valida unicidad, FKs y carga
del agregado. No se atribuye una mejora de latencia medida ni un EXPLAIN de
volumen productivo: los consumidores de bandeja y publicación son del grupo 4.

| Índice Ola 2 | Tabla app | Columnas | Tipo | Motivo | Impacto esperado | Costo |
|---|---|---|---|---|---|---|
| PK_nutrition_prescription_events | nutrition_prescription_events | id | PK B-tree | Identidad de evento | Lookup puntual | Una entrada por acción |
| ix_nutrition_prescription_events_history | nutrition_prescription_events | prescription_id,occurred_at | B-tree | FK y bitácora ordenada de una versión | Acota la historia por versión | Una entrada por acción |

Se crea en tabla nueva vacía; sin cambios a índices legacy ni bloqueo de tablas
clínicas grandes. La prueba de rollback valida la persistencia atómica del evento.

### Nutrición Ola 6: reservas

| Índice | Tabla app | Columnas | Uso y costo |
|---|---|---|---|
| uq_nutrition_draft_patient_battery | nutrition_draft_reservations | patient_id,battery_assignment_id | Unique B-tree; idempotencia de evento/reintento, una entrada por reserva |
| ix_nutrition_draft_pending | nutrition_draft_reservations | state,next_attempt_at | B-tree; cola vencida y lease recuperable, se actualiza al cambiar estado |

Ambos índices nacen en tabla nueva, sin reconstruir índices de datos clínicos.
El PK UUID permite reencontrar el borrador correlacionado. No se atribuye una
latencia productiva medida; validar el plan con volumen operativo de reservas.


## Capacidad corta de ubicación SOS

| Index | Tabla | Columnas | Tipo | Motivo | Query que beneficia | Impacto esperado | Costo potencial |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `ux_sos_alerts_location_link_hash` | `app.sos_alerts` | `location_link_hash` | UNIQUE B-tree parcial (`IS NOT NULL`) | Resolver una capacidad privada sin escanear alertas ni cargar PII; unicidad de digest | `WHERE location_link_hash = @hash LIMIT 1`, proyección id/estado/fecha/GPS | Lookup de alta selectividad; creación concurrente; sin backfill | Una entrada SHA-256 hex por alerta nueva con GPS; filas antiguas/null no ocupan entrada |

## Community: directed member blocking

| Index | Table | Columns | Purpose / cost |
| --- | --- | --- | --- |
| `ix_profile_blocks_blocker_blocked` | `community.profile_blocks` | blocker_profile_id, blocked_profile_id | Unique B-tree; idempotent directed choices, own list and forward existence checks. One entry per choice. |
| `ix_profile_blocks_blocked` | `community.profile_blocks` | blocked_profile_id | B-tree; reverse visibility checks and profile-delete FK cascade. One entry per choice. |

Migration `20261110180222_AddCommunityProfileBlocks` creates the empty table,
indexes and bounded recursive SQL visibility function together. No legacy-table
index rebuild or data backfill. The function uses existing comment/post UUID PKs
and both block directions; malformed/cyclic paths fail closed. Query filters run
in PostgreSQL before pagination; raw DM/group summary SQL includes the same
predicate before DISTINCT/LIMIT. Functional PostgreSQL tests cover translation
and behavior, including pagination and nested content. Production-scale EXPLAIN,
volume/load testing and latency claims are intentionally left for Diomedes.

## Versioned consent receipts

| Index | Table | Columns | Purpose / cost |
| --- | --- | --- | --- |
| `uq_legal_acceptance_user_request` | `app.legal_document_acceptances` | user_id, idempotency_key | Unique B-tree; exact retry identity per user, one entry per acceptance. |
| `ix_legal_acceptance_user_scope_version` | same | user_id, scope, legal_document_version_id | B-tree; current-scope acceptance checks and own active receipt lookup, one entry per acceptance. |
| `IX_legal_document_acceptances_legal_document_version_id` | same | legal_document_version_id | B-tree; restrictive FK checks preserving published evidence, one entry per acceptance. |

These indexes are created on a new empty table by migration
`20261110174324_AddLegalConsentReceipts`; existing clinical tables are untouched.
Own scope results are bounded to the configured seven scopes. Isolated
PostgreSQL tests check current/stale receipt queries, concurrent idempotency,
withdrawal, immutability and migration up/down/up. No load claim is made.
# WhatsApp — canal (2026-11-12)

Fase 10: `IX_binding_sessions_wa_id`, único B-tree en
`whatsapp.binding_sessions(wa_id)`, permite lookup/claim por número y una sola cuota
persistida entre sesiones/reinicios. Costo: una entrada por número, sin índices de
documento/código ni cambios de índices en otros módulos. La consulta inicial de
documento pertenece a Patients y proyecta como máximo dos identidades; no crea DDL
en app. La nueva tabla comienza vacía; el índice se crea junto con la tabla.

| Índice | Tabla | Columnas | Tipo | Motivo / consulta | Impacto | Costo |
|---|---|---|---|---|---|---|
| IX_raw_events_wamid | whatsapp.raw_events | wamid | Único B-tree | Dedupe atómico de reenvíos Meta | Búsqueda puntual | Una entrada por mensaje |
| IX_raw_events_next_attempt_at | whatsapp.raw_events | next_attempt_at, filtro processed_at IS NULL | B-tree parcial | Replay de eventos pendientes vencidos | Polling limitado | Solo pendientes |
| IX_patient_links_wa_id | whatsapp.patient_links | wa_id | Único B-tree | Resolver canal sin consultar perfiles | Lookup puntual | Una entrada por vínculo |
| IX_patient_links_patient_id | whatsapp.patient_links | patient_id | Único B-tree | Un número por paciente en v1 | Evita identidad ambigua | Una entrada por vínculo |
| IX_conversations_patient_id | whatsapp.conversations | patient_id | Único B-tree | Hilo estable por paciente | Upsert y consulta puntual | Una entrada por conversación |
| IX_reminders_source_key | whatsapp.reminders | source_key | Único B-tree | Deduplicar motivo/día/asignación entre schedulers | Inserción idempotente | Una entrada por motivo |
| IX_reminders_patient_id_kind | whatsapp.reminders | patient_id, kind; Pending | Único parcial | Un pendiente por paciente/tipo | Evita carreras de frecuencia | Solo pendientes |
| IX_reminders_next_attempt_at | whatsapp.reminders | next_attempt_at; Pending | Parcial | Claim de intentos vencidos | Polling acotado | Solo pendientes |
| IX_reminders_assignment_id | whatsapp.reminders | assignment_id no nulo | Parcial | Hook de evaluación completada | Cancelación puntual | Solo evaluaciones |
| IX_reminder_deliveries_reminder_id_attempt | whatsapp.reminder_deliveries | reminder_id, attempt | Único B-tree | Auditar intentos, cubre FK del mismo schema | No duplica número de intento | Una entrada por intento |
| IX_reminder_deliveries_patient_id_kind_accepted_at | whatsapp.reminder_deliveries | patient_id, kind, accepted_at no nulo | Parcial | Separación mínima 24 h por tipo | Max temporal indexable | Solo aceptados |

## Plantilla por semana — Fase 1.3

`uq_weekly_day_templates_template_week_day_task`: UNIQUE B-tree sobre
`(template_id, COALESCE(week_number,0), weekday, task_code)`. Conserva una única
fila genérica por día/tarea y permite una por semana específica. Los nombres
físicos `weekday` y `task_code` corresponden a `day_of_week` y `task_type` del contrato.
Reemplaza `uq_weekly_day_templates_template_weekday_task`; se crea antes de retirar
el anterior, ambos CONCURRENTLY y fuera de transacción. Coste: un índice por escritura.
No se usa otro índice equivalente en el modelo EF (no representa expresiones).
Volumen local: 84 filas; validación PostgreSQL con 10.000 filas adicionales.
Reversa protegida: exportar/retirar las específicas; nunca se descartan automáticamente.
Un CONCURRENTLY interrumpido puede dejar índice inválido: comprobar `pg_index.indisvalid`,
retirar solo el inválido y reintentar durante la ventana de mantenimiento.

## Biblioteca de medios — Fase 1.8

`ix_media_items_tags`: GIN (`tags jsonb_path_ops`) para `tags @> '["etiqueta"]'::jsonb`
(y varias etiquetas con AND). Se aplica antes de COUNT/OFFSET/LIMIT y combina los
filtros existentes. Creado CONCURRENTLY mediante SQL, fuera del modelo EF;
JSONB con conversión de lista y comparador estructural para detectar ediciones.
Coste: mantenimiento de GIN en escrituras de etiquetas. Volumen local: 55 medios.
Prueba PostgreSQL: 10.000 medios, etiqueta poco frecuente, ANALYZE + EXPLAIN ANALYZE
confirman uso del índice. No se añade un B-tree por origen de baja cardinalidad.


## Ciclos nutricionales (3.1)

| índice | Tabla | Columnas | Tipo | Motivo/consulta | Impacto/costo |
|---|---|---|---|---|---|
| uq_nutrition_cycles_patient_number | app.nutrition_cycles | patient_id, number | B-tree único | numeración por paciente, listado y MAX al publicar bajo lock | evita huecos por carreras y duplicados; una entrada por ciclo |

La PK id cubre la FK desde prescripciones. El índice existente
`uq_nutrition_prescriptions_cycle_version` ya cubre el prefijo cycle_id; no se
añade un índice redundante para esa FK. El índice compuesto de ciclos cubre
también la FK patient_id.

## Reintentos de registros nutricionales (3.6)

| Índice | Tabla | Columnas | Tipo | Motivo/consulta | Impacto/costo |
|---|---|---|---|---|---|
| PK_nutrition_intake_requests | app.nutrition_intake_requests | patient_id, client_request_id | B-tree único | dedupe por paciente/clave, también FK patient_id | una entrada por operación con clave |
| ix_intake_requests_habit | app.nutrition_intake_requests | habit_check_id | B-tree | FK y búsqueda de operaciones vinculadas al hábito | una entrada por operación con clave |

Tabla nueva vacía al migrar: índices normales sin bloqueo de tablas existentes.
No duplica índices de patient_id: lo cubre el prefijo izquierdo de la PK.

## Revisión diaria nutricional (3.8a)

| Índice | Tabla | Columnas | Tipo | Motivo/consulta | Impacto/costo |
|---|---|---|---|---|---|
| PK_nutrition_intake_day_reviews | app.nutrition_intake_day_reviews | patient_id, local_date | B-tree único | una marca por paciente/día; unión del contador y rango | una entrada por día revisado; cubre FK patient_id |
| ix_intake_day_reviews_cycle | app.nutrition_intake_day_reviews | cycle_id | B-tree | FK y consulta de revisiones por ciclo | una entrada por marca |

Tabla nueva vacía al migrar. El contador de días usa el índice existente
`ix_intake_logs_patient_date` de registros; no se añade índice de updated_at
ni se duplica el prefijo patient_id de la PK.

## Ejemplos anclados del ciclo (3.8b)

| Índice | Tabla | Columnas | Tipo | Motivo/consulta | Impacto/costo |
|---|---|---|---|---|---|
| PK_nutrition_cycle_highlights | app.nutrition_cycle_highlights | cycle_id, intake_log_id | B-tree único | upsert sin duplicados y lista por ciclo; cubre FK cycle_id | una entrada por ejemplo |
| ix_cycle_highlights_intake | app.nutrition_cycle_highlights | intake_log_id | B-tree | FK al registro vivo, protege anclajes al corregir | una entrada por ejemplo |

Tabla nueva sin backfill; no se añade un índice redundante de cycle_id ni
una copia de los datos nutricionales. Página limitada a 100 ejemplos por petición.

## Cierre del ciclo nutricional (3.9)

| Índice | Tabla | Columnas | Tipo | Motivo/consulta | Impacto/costo |
|---|---|---|---|---|---|
| uq_nutrition_cycle_reviews_cycle | app.nutrition_cycle_reviews | cycle_id | B-tree único | una revisión por ciclo, unión para lectura; cubre FK | una entrada por cierre |
| IX_nutrition_cycle_reviews_next_prescription_id | app.nutrition_cycle_reviews | next_prescription_id | B-tree | FK a la publicación atómica siguiente | una entrada por revisión |
| ix_nutrition_cycle_attachments_review | app.nutrition_cycle_attachments | review_id | B-tree | adjuntos del cierre y FK | una entrada por archivo |
| uq_nutrition_cycle_attachment_key | app.nutrition_cycle_attachments | storage_key | B-tree único | original privado sin reutilización de claves | una entrada por archivo |

PK UUID de revisión/adjunto cubren la búsqueda de descarga. Tablas nuevas
vacías, sin índices concurrentes ni bloqueo de datos antiguos.

## Borradores IA del paciente (4.3)

| Índice | Tabla | Columnas | Tipo | Motivo/consulta | Impacto/costo |
|---|---|---|---|---|---|
| PK_patient_ai_briefs | app.patient_ai_briefs | id | B-tree único | identidad del borrador y consulta puntual | una entrada por generación |
| ix_patient_ai_briefs_patient_kind_generated | app.patient_ai_briefs | patient_id, kind, generated_at DESC, id DESC | B-tree | historial y último borrador por paciente/tipo; prefijo cubre la FK | una entrada por generación; orden estable sin sort, costo de mantener historial |

Tabla nueva vacía al migrar; sin índice redundante por paciente/estado/hash ni unicidad
por hash. EXPLAIN (ANALYZE, BUFFERS) con 4.000 filas verifica acceso por el índice compuesto.
Consulta, decisión D28 y reversa: [borradores IA](../modules/program-progress/PATIENT-AI-BRIEFS.md).

## SOS WhatsApp (KAN-66)

Tabla nueva `app.sos_whatsapp_deliveries`; sin índices sobre tablas existentes.

| Índice | Columnas / tipo | Consulta y motivo | Costo |
|---|---|---|---|
| IX_sos_whatsapp_deliveries_alert_id_destination | alert_id, destination / único B-tree | Un envío por alerta/teléfono; cubre FK y consulta de alerta | Una inserción por contacto distinto |
| IX_sos_whatsapp_deliveries_state_next_attempt_at | state, next_attempt_at / B-tree | Worker encuentra pendientes vencidos sin recorrer historial | Se actualiza al reintentar/finalizar |
| IX_sos_whatsapp_deliveries_lease_until | lease_until / B-tree parcial Processing | Recuperar reservas huérfanas como Unknown | Solo reservas activas |

## Bienvenidas (KAN-86)

Solo tablas nuevas vacías: B-tree normales, sin bloqueo de tablas con datos.

| Tabla / índice | Columnas | Uso / costo |
|---|---|---|
| auth.WelcomeEmailDeliveries / único DeduplicationKey | DeduplicationKey | Bienvenida por cuenta o reenvío por invitación; una entrada por entrega |
| auth.WelcomeEmailDeliveries / Status_NextAttemptAt | Status, NextAttemptAt | Lotes de pendientes vencidos y recuperación de leases; cambia al reintentar |
| auth.WelcomeEmailDeliveries / UserId, InvitationId | Cada FK | Estado por usuario y búsqueda/revocación de invitación; entradas por entrega |
| erp.welcome_email_finalizations / PK | UserId | Confirmación idempotente por usuario (`user_id`) |
| erp.welcome_email_finalizations / NextAttemptAt parcial | next_attempt_at WHERE completed_at IS NULL | Reintentos API→Auth; solo pendientes |

## Control de medicamentos — seguimiento (2026-11-18)

Índices de tablas nuevas; no se construyen índices bloqueantes sobre tablas
anteriores. La paginación siempre aplica el ámbito autorizado antes de contar.
Los planes se verifican en PostgreSQL18 de QA; para las tablas recién creadas y
pequeñas un seq-scan es esperable. No se atribuye una prueba de carga productiva.

| Índice | Tabla | Columnas | Tipo | Motivo | Consulta | Efecto/costo |
| --- | --- | --- | --- | --- | --- | --- |
| `IX_medication_alert_followups_alert_id_created_at` | `app.medication_alert_followups` | `alert_id, created_at` | B-tree | FK y consulta por recurso | `WHERE alert_id = @id` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_alert_followups_patient_id` | `app.medication_alert_followups` | `patient_id` | B-tree | Alcance por paciente y paginación/orden | `WHERE patient_id = @patient ORDER BY patient_id` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_audit_entries_action_created_at` | `app.medication_audit_entries` | `action, created_at` | B-tree | Filtro de acción/fecha de auditoría | `WHERE action = @action ORDER BY created_at DESC` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_audit_entries_actor_id_created_at` | `app.medication_audit_entries` | `actor_id, created_at` | B-tree | Filtro de usuario/fecha de auditoría | `WHERE actor_id = @actor ORDER BY created_at DESC` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_audit_entries_patient_id_created_at` | `app.medication_audit_entries` | `patient_id, created_at` | B-tree | Alcance por paciente y paginación/orden | `WHERE patient_id = @patient ORDER BY created_at` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_effect_followups_patient_id` | `app.medication_effect_followups` | `patient_id` | B-tree | Alcance por paciente y paginación/orden | `WHERE patient_id = @patient ORDER BY patient_id` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_effect_followups_report_id_created_at` | `app.medication_effect_followups` | `report_id, created_at` | B-tree | FK y consulta por recurso | `WHERE report_id = @id` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_effect_reports_patient_id_created_at` | `app.medication_effect_reports` | `patient_id, created_at` | B-tree | Alcance por paciente y paginación/orden | `WHERE patient_id = @patient ORDER BY created_at` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_effect_reports_treatment_id` | `app.medication_effect_reports` | `treatment_id` | B-tree | FK y consulta por recurso | `WHERE treatment_id = @id` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_monitoring_alerts_patient_id_dedup_key` | `app.medication_monitoring_alerts` | `patient_id, dedup_key` | B-tree único | Unicidad por episodio de alerta | `WHERE patient_id = @patient AND dedup_key = @key` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_monitoring_alerts_status_updated_at` | `app.medication_monitoring_alerts` | `status, updated_at` | B-tree | Filtro y orden de alertas | `WHERE status = @status ORDER BY updated_at DESC` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_monitoring_alerts_treatment_id` | `app.medication_monitoring_alerts` | `treatment_id` | B-tree | FK y consulta por recurso | `WHERE treatment_id = @id` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_monitoring_operations_patient_id_client_request_~` | `app.medication_monitoring_operations` | `patient_id, client_request_id` | B-tree único | Idempotencia de operaciones | `WHERE patient_id = @patient AND client_request_id = @operation` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_stock_movements_dose_id` | `app.medication_stock_movements` | `dose_id` | B-tree | FK y consulta por recurso | `WHERE dose_id = @id` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_stock_movements_intake_event_id` | `app.medication_stock_movements` | `intake_event_id` | B-tree único | Un único movimiento por evento de toma | `WHERE intake_event_id = @event` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_stock_movements_patient_id_recorded_at` | `app.medication_stock_movements` | `patient_id, recorded_at` | B-tree | Alcance por paciente y paginación/orden | `WHERE patient_id = @patient ORDER BY recorded_at` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_stock_movements_supply_id_recorded_at` | `app.medication_stock_movements` | `supply_id, recorded_at` | B-tree | FK y consulta por recurso | `WHERE supply_id = @id` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_supplies_patient_id_expires_on` | `app.medication_supplies` | `patient_id, expires_on` | B-tree | Alcance por paciente y paginación/orden | `WHERE patient_id = @patient ORDER BY expires_on` | Lectura acotada/constraint; mantenimiento en cada INSERT |
| `IX_medication_supplies_treatment_id` | `app.medication_supplies` | `treatment_id` | B-tree único | FK y consulta por recurso | `WHERE treatment_id = @id` | Lectura acotada/constraint; mantenimiento en cada INSERT |

### Sincronización de baterías iniciales (KAN-94)

`ix_health_test_battery_measurement_sync_due` es un B-tree parcial sobre
`app.health_test_battery_assignments (battery_id, measurements_sync_due_at, id)`.
Cubre las asignaciones completadas con reintento pendiente. El reconciliador
filtra por batería y vencimiento, y ordena por fecha e ID. Al confirmar la
proyección, la asignación sale del índice. Se construye concurrentemente.

## Bienvenida de pacientes desde el ERP

| Índice | Uso |
|---|---|
| `erp.patient_welcome_requests` PK `patient_id` | Una solicitud por paciente y consulta durante OTP |
| `erp.patient_welcome_requests (requested_at, patient_id)` parcial | Lotes de solicitudes aún sin transferir |
| `auth.WelcomeEmailDeliveries (PatientId)` único parcial | Una entrega de alta por paciente sin indexar entregas de cuenta |

## Catálogo de medicamentos de EE. UU.

| Índice | Uso | Mantenimiento |
|---|---|---|
| PK `app.rxterms_products(rx_cui)` | Referencia del tratamiento y sincronización idempotente | Una entrada por presentación |
| `ix_rxterms_search_trgm` | GIN trigram de `search_text` para filas activas | Actualización al publicar una edición |
| Índice FK de `app.medication_treatments(rx_cui)` | Referencias a la presentación por RxCUI | Se actualiza al crear tratamientos |

`app.medication_patient_state` usa la PK `id` del paciente para consultar la
versión de la agenda y sus preferencias. La consulta no toca tablas de eventos,
prescripciones ni bitácora.

## Motor 365 (KAN-134)

Todos los índices del módulo son B-tree y se construyen sobre tablas nuevas.
Cada fila mantiene sus índices al insertarse. Los índices de fechas y de
claves foráneas agregan costo de escritura a cambio de lecturas acotadas y
validaciones eficientes al consultar o borrar los registros referenciados.

| Tabla | Claves e índices |
|---|---|
| `app.person` | PK `(patient_id)` para el vínculo uno a uno con el paciente. |
| `app.consent` | PK `(person_id, acceptance_id)`, único `(acceptance_id)` para un solo vínculo por recibo y `(person_id, recorded_at)` para historial. |
| `app.screening` | PK `(person_id, submission_id)`, único `(person_id, submission_id, answers_complete)` para la FK de caché e índice `(person_id, recorded_at)` para historial. |
| `app.daily_log` | PK `(person_id, day)` para el día del programa, único `(person_id, log_date)` para el día local e índice `(log_date)` para rangos globales. |
| `app.engine_params` | PK `(version)`, UNIQUE `(version, engine_ver)` para validar las versiones juntas e índice `(created_at)`. |
| `app.plan_snapshot` | PK `(person_id, plan_version, params_version)` para caché, índices `(person_id, submission_id)` y `(params_version, engine_ver)` para FK, y `(generated_at)` para caducidad. |
| `app.engine_event` | PK `(id)`, índices `(person_id, day)`, `(occurred_at)` y FK `(params_version, engine_ver)`. |
| `app.audit_log` | PK `(id)`, índices `(person_id, occurred_at)` y `(occurred_at)` para auditoría temporal por paciente y global. |
| `app.professional_review` | PK `(id)`, índices FK `(person_id, submission_id)` y `(professional_id)`, e índice `(person_id, reviewed_at)` para historial. |


## Ajustes de IA del Motor 365

`app.ai_plan_decision` tiene un índice único por `(person_id, day, sequence)`
para la última decisión y el histórico paginado con cursor. El índice único de
`reverts` impide revertir dos veces la misma decisión. Ambos se crean con la
tabla vacía, sin construir índices sobre tablas pobladas.


## Auditoría por organización

`audit.ix_activity_logs_tenant_time` indexa `metadata->>'tenant_id'`, `occurred_at DESC` e `id DESC` para la consulta en el ámbito de una organización. El predicado parcial excluye los eventos sin tenant. La migración KAN-155 crea el índice de forma concurrente. La pertenencia clínica reutiliza las PK de `erp.clinics`, `app.patient_profiles` y de cada padre, y el índice `ix_patient_profiles_clinic_id`.
