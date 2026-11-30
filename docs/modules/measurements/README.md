# Módulo: Mediciones self-service del móvil (Fase 7)

Lecturas propias del paciente para la APP móvil (`aud=app`): mediciones
paginadas por cursor y serie diaria por métrica. El paciente se deriva SIEMPRE
del JWT (`ICurrentContext.UserId` → `patient_profiles.user_id` en el handler,
anti-IDOR): sin perfil → 404, nunca datos ajenos ni 403 que confirme
existencias. Sin permisos ERP (convención `me/*`).

## Endpoints

| Método y ruta                    | Query params                                                                                                    | Respuesta                                                                                                                                                                                                                                                        |
| -------------------------------- | --------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `GET /api/v1/me/measurements`    | `pageSize?` (default 20, rango 1–100), `cursor?` (opaco), `codes?` (CSV de códigos canónicos, case-insensitive) | `200` con `CursorPagedResult<MeasurementItemDto>` (`items`, `nextCursor`, `hasNextPage`); `400` PageSize/códigos/cursor inválidos; `401` sin JWT; `404` sin perfil                                                                                               |
| `GET /api/v1/me/metrics-history` | `codes?` (CSV, vacío = defaults `bmi,hba1c,body_fat`), `days?` (default 180, rango 7–365 estricto)              | `200` con `MetricsHistoryResponseDto` (misma forma que `GET /api/v1/program/me/metrics-history`); `400` códigos desconocidos (`METRICS_UNKNOWN`) o días fuera de rango; `401` sin JWT; `404` sin perfil. NUNCA 404 `NO_ACTIVE_ENROLLMENT` (no exige inscripción) |

`MeasurementItemDto` es mínimo a propósito: `id, metricCode, metricName,
value, unitCode, unitSymbol, observedAt, source`. Sin notas clínicas,
`createdBy`, `encounterId`, `batchId` ni `sourceKey` (minimización de PHI).

## Queries

Paginada (una sola query set-based, `AsNoTracking`, sin N+1):

```sql
SELECT cm.id, mm.code, mm.name, cm.value, u.code, u.symbol, cm.observed_at, cm.source
FROM app.clinical_measurements cm
JOIN app.measurement_metrics mm ON cm.metric_id = mm.id
JOIN app.unit_of_measures u ON cm.unit_id = u.id
WHERE cm.patient_id = @patientId
[-- AND lower(mm.code) IN (@codes)]
[-- AND (cm.observed_at, cm.id) < (@observedAt, @cursorId)]  -- keyset
ORDER BY cm.observed_at DESC, cm.id DESC
LIMIT @pageSize + 1;  -- peek para HasNextPage, sin COUNT
```

Cursor opaco: `Base64(observedAt ISO-8601 round-trip + '|' + id)`.
Serie diaria: reutiliza la proyección de `MetricsHistoryRepository`
(`BuildCachePayload` + `TrimToRequest`, ventana UTC de 365d sin inscripción).

## Índices

Índice actual: `ix_clinical_measurements_patient_observed` en
`(patient_id, observed_at)` (ver `ClinicalMeasurementConfiguration`).
Volumen medido: 1289 filas totales; paciente demo con 168 filas.

### EXPLAIN (ANALYZE, BUFFERS) — 2026-09-24, PostgreSQL local, paciente demo (168 filas)

Base (`LIMIT 21`, sin filtro):

- `Index Scan using ix_clinical_measurements_patient_observed`
  (`Index Cond: patient_id = ...`, 1 búsqueda) — SIN `Seq Scan`.
- `Incremental Sort` (`observed_at DESC, id DESC`, `Presorted Key:
observed_at`, quicksort 28kB) + `Nested Loop` con `Memoize` en los PK de
  métrica y unidad (15+21 hits de caché).
- Short-circuit por `LIMIT`: leyó 29 filas del grupo (mismo `observed_at` de
  lote) para emitir 21.
- `Buffers: shared hit=78 read=5` · ejecución 2,7 ms (planificación 5,0 ms).

Con filtro `lower(mm.code) IN ('weight','bmi')`:

- `Bitmap Index Scan` sobre el MISMO índice (168 filas, 7 bloques exactos) +
  `Sort` quicksort 28kB; el filtro corre sobre 14 métricas cacheadas
  (`Memoize`, 154 hits), nunca sobre las mediciones.
- `Buffers: shared hit=91` · ejecución 0,66 ms. El planner subestima
  (`rows=3` vs 24 reales con `ANY` sobre función) — sin impacto a esta escala.

Veredicto: el índice existente cubre ambas variantes. **Sin migración.**

### Índice adicional evaluado y diferido

Un compuesto `(patient_id, metric_id, observed_at DESC)` solo tendría sentido
si el filtro por código dejara de resolverse en las ~14 filas del catálogo
(escala de millones de filas por paciente o p95 > 100 ms). **NO crear sin
aprobación explícita**: re-medir con `EXPLAIN (ANALYZE, BUFFERS)` cuando un
paciente supere ~100k filas.

## Caché

- `GET /me/metrics-history`: contexto completo por paciente
  (`my-metrics-history:{patientId}:v1`, TTL 5 min, fail-open). Clave SEPARADA
  de `metrics-history:{patientId}:v1` (programa) porque las ventanas difieren
  (UTC vs zona de la inscripción).
- `GET /me/measurements`: sin caché (keyset puro O(log n); el cursor ya evita
  `OFFSET`/`COUNT`).

## Archivos

- `src/CoppAddresd.Application/Features/Measurements/Queries/GetMyMeasurements/`
  (query, DTO mínimo, `CursorPagedResult`)
- `src/CoppAddresd.Application/Features/Measurements/Queries/GetMyMetricsHistory/`
- `src/CoppAddresd.Infrastructure/Repositories/PatientMeasurementRepository.cs`
- `GET /api/v1/me/*` en `src/CoppAddresd.Api/Controllers/MyPatientProfileController.cs`

## Registro unificado de signos vitales (KAN-159)

La app autenticada usa `GET /api/v1/me/vitals?days=90` y
`PUT /api/v1/me/vitals`. Solo acepta la audiencia `app` y resuelve la persona
desde el JWT. La escritura recibe `id`, `metric`, `value`, `observedAt`,
`source` y opcionalmente `diastolic`, `device` y `note`. `id` repetido con
la misma captura devuelve 204 sin duplicar. Con otro contenido devuelve 409.
La consulta devuelve `today` (día actual en la zona horaria del perfil)
y `days` (una lectura vigente más revisiones por día y tipo). Las lecturas
se ordenan por instante de captura, registro y clave. La app usa `today`
para que las ventanas de historial no cambien si el paciente viaja o si
el reloj del dispositivo usa otra zona horaria. La ventana de consulta
(1–90 días) no elimina datos.

| Tipo | Unidad almacenada |
| --- | --- |
| heartRate | bpm |
| bloodPressure | mmHg, con sistólica y diastólica |
| oxygen | % |
| steps | count |
| sleep | h |
| weight | kg |
| temperature | °C |
| glucose | mg/dL |

Las conversiones kg/lb y °C/°F son de presentación. La normalización de
minutos históricos a horas ocurre al leer la proyección y no modifica el
registro clínico de entrada. Las notas nuevas solo aparecen en la vista del
titular y las notas clínicas preexistentes no se exponen. Manual, Apple,
Reloj y Health Connect conservan su procedencia cuando existe. Un origen
histórico genérico `device` no se atribuye a un dispositivo específico.

### Migración, retención e índices

`20261127151000_AddWellnessVitalsLedger` agrega el registro de capturas y
una función de lectura que integra las mediciones de catálogo anteriores,
incluidas escrituras posteriores de las rutas clínicas. No junta presión de
lotes o canales distintos. Dos componentes sin pareja, estados pendientes
y unidades no reconocidas permanecen en el origen sin sintetizar valores.
Para pasos y sueño, un registro genérico que coincide en instante y valor con
una captura nativa identificada no se presenta como una segunda captura.
La función no necesita actividad clínica copiada ni bloqueo de escritura
en las tablas anteriores. El rollback físico se permite solo sin capturas
de cuenta. Con datos, revertir el binario dejando las estructuras aditivas.

La clave `(patient_id,id)` asegura la idempotencia y
`ix_wellness_vitals_patient_observed_metric` acota lecturas por titular,
instante y tipo. La función reutiliza `ix_clinical_measurements_patient_observed`
para el tramo histórico. El borrado físico del perfil elimina el registro
nuevo por FK, el borrado lógico revoca acceso y la anonimización de cuenta
quita identificadores de dispositivo y texto libre. No se introduce un plazo
nuevo de borrado clínico. La exportación acotada incluye valores y procedencia
del registro de bienestar, sin notas ni identificadores de dispositivo.

Los SQL en `scripts/qa/kan-159/` requieren una BD desechable. Sembrar antes
de aplicar la migración y luego ejecutar `reconcile.sql`. El ensayo preservó
6 filas clínicas y proyectó 5 lecturas canónicas, incluido un par de presión.
`device-replay.sql` comprueba deduplicación y permisos de anonimización y
revierte sus escrituras de prueba.
