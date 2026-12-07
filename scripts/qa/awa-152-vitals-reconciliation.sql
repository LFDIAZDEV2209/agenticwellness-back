-- Ejecutar con psql -X -qAt -f sobre una copia autorizada posterior a la migración.
-- Solo emite un JSON agregado. Una diferencia con el respaldo no prueba pérdida histórica.
\set ON_ERROR_STOP on

BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '60s';
SET LOCAL lock_timeout = '3s';
SET LOCAL search_path = pg_catalog;
-- Hace fallar la consulta si RLS filtraría el inventario. No concede acceso ni elude RLS.
SET LOCAL row_security = off;

DO $verify$
BEGIN
    IF to_regclass('public."__EFMigrationsHistory"') IS NULL THEN
        RAISE EXCEPTION 'AWA-152: falta el historial de migraciones del backend';
    END IF;
    IF NOT EXISTS (
        SELECT FROM public."__EFMigrationsHistory"
        WHERE "MigrationId" = '20261118214000_ConsolidateLegacyVitalSigns'
    ) THEN
        RAISE EXCEPTION 'AWA-152: la migración de signos vitales no está aplicada';
    END IF;
    IF NOT EXISTS (
        SELECT FROM pg_class WHERE oid = to_regclass('app.vital_signs_legacy') AND relkind = 'r'
    ) OR NOT EXISTS (
        SELECT FROM pg_class WHERE oid = to_regclass('app.vital_signs') AND relkind = 'v'
    ) THEN
        RAISE EXCEPTION 'AWA-152: no se encontró la tabla de respaldo y la vista de compatibilidad esperadas';
    END IF;
END
$verify$;

WITH supported (code, expected_unit) AS (
    VALUES ('weight', 'kg'), ('height', 'cm'), ('systolic_bp', 'mmhg'),
           ('diastolic_bp', 'mmhg'), ('heart_rate', 'bpm'), ('temperature_c', 'celsius'),
           ('o2_saturation', 'pct')
), catalog AS (
    SELECT s.*, m.id AS metric_id, u.id AS unit_id
    FROM supported s
    LEFT JOIN app.measurement_metrics m ON m.code = s.code
    LEFT JOIN app.unit_of_measures u ON u.code = s.expected_unit
), header_counts AS (
    SELECT count(*) AS total,
           count(*) FILTER (WHERE num_nonnulls(weight_kg, height_cm, systolic, diastolic,
                         heart_rate, temperature_c, o2_saturation) > 0) AS with_retained_values
    FROM app.vital_signs_legacy
), retained AS MATERIALIZED (
    SELECT 'legacy-vitals:' || h.id || ':' || x.code AS bridge_key, x.code, x.reading
    FROM app.vital_signs_legacy h
    CROSS JOIN LATERAL (VALUES
        ('weight', h.weight_kg), ('height', h.height_cm), ('systolic_bp', h.systolic::numeric),
        ('diastolic_bp', h.diastolic::numeric), ('heart_rate', h.heart_rate::numeric),
        ('temperature_c', h.temperature_c), ('o2_saturation', h.o2_saturation::numeric)
    ) AS x(code, reading)
    WHERE x.reading IS NOT NULL
), bridge_checks AS (
    SELECT c.idempotency_key AS bridge_key, c.batch_id, k.code, c.value,
           'legacy-vitals:' || h.id || ':' || k.code AS linked_slot_key,
           h.id IS NULL AS missing_header,
           h.id IS NOT NULL AND c.patient_id IS DISTINCT FROM h.patient_id AS wrong_patient,
           k.unit_id IS NULL OR c.unit_id IS DISTINCT FROM k.unit_id AS invalid_metric_or_unit,
           (c.idempotency_key LIKE 'legacy-vitals:%') IS NOT TRUE
               OR c.id IS DISTINCT FROM md5(c.idempotency_key)::uuid
               OR (c.batch_id IS NOT NULL AND k.code IS NOT NULL
                   AND c.idempotency_key IS DISTINCT FROM 'legacy-vitals:' || c.batch_id || ':' || k.code)
               AS wrong_key_or_id,
           c.source IS DISTINCT FROM 'legacy' OR c.status IS DISTINCT FROM 'confirmed'
               OR c.source_key IS NOT NULL OR c.reported_by IS NOT NULL OR c.source_channel IS NOT NULL
               AS wrong_provenance,
           h.id IS NOT NULL AND (
               c.observed_at IS DISTINCT FROM h.measured_at
               OR c.recorded_at IS DISTINCT FROM h.created_at
               OR c.created_at IS DISTINCT FROM h.created_at
           ) AS wrong_timestamps
    FROM app.clinical_measurements c
    LEFT JOIN app.vital_signs_legacy h ON h.id = c.batch_id
    LEFT JOIN catalog k ON k.metric_id = c.metric_id
    WHERE c.idempotency_key LIKE 'legacy-vitals:%' OR c.source = 'legacy'
), bridge AS MATERIALIZED (
    SELECT *, missing_header OR wrong_patient OR invalid_metric_or_unit OR wrong_key_or_id
                  OR wrong_provenance OR wrong_timestamps AS invalid
    FROM bridge_checks
), retained_outcomes AS (
    SELECT r.code, CASE
        WHEN count(b.bridge_key) = 0 THEN 'missing_key'
        WHEN count(b.bridge_key) > 1 OR bool_or(b.invalid) THEN 'invalid_or_duplicate_key'
        WHEN bool_or(b.value IS NOT DISTINCT FROM r.reading) THEN 'matched'
        ELSE 'different_value'
    END AS outcome
    FROM retained r
    LEFT JOIN bridge b ON b.bridge_key = r.bridge_key
    GROUP BY r.code, r.bridge_key
), retained_by_metric AS (
    SELECT code, count(*) AS retained_values,
           count(*) FILTER (WHERE outcome = 'matched') AS matched,
           count(*) FILTER (WHERE outcome = 'missing_key') AS missing_key,
           count(*) FILTER (WHERE outcome = 'different_value') AS different_value,
           count(*) FILTER (WHERE outcome = 'invalid_or_duplicate_key') AS invalid_or_duplicate_key
    FROM retained_outcomes
    GROUP BY code
), bridge_by_metric AS (
    SELECT code, count(*) AS bridge_rows FROM bridge GROUP BY code
), metrics AS (
    SELECT k.code, k.expected_unit, coalesce(r.retained_values, 0) AS retained_values,
           coalesce(r.matched, 0) AS matched, coalesce(r.missing_key, 0) AS missing_key,
           coalesce(r.different_value, 0) AS different_value,
           coalesce(r.invalid_or_duplicate_key, 0) AS invalid_or_duplicate_key,
           coalesce(b.bridge_rows, 0) AS bridge_rows
    FROM catalog k
    LEFT JOIN retained_by_metric r USING (code)
    LEFT JOIN bridge_by_metric b USING (code)
), retained_counts AS (
    SELECT sum(retained_values)::bigint AS values, sum(matched)::bigint AS matched,
           sum(missing_key)::bigint AS missing_key, sum(different_value)::bigint AS different_value,
           sum(invalid_or_duplicate_key)::bigint AS invalid_or_duplicate_key
    FROM metrics
), bridge_counts AS (
    SELECT count(*) AS rows, count(*) FILTER (WHERE invalid) AS invalid_rows,
           count(*) FILTER (WHERE missing_header) AS missing_header,
           count(*) FILTER (WHERE wrong_patient) AS wrong_patient,
           count(*) FILTER (WHERE invalid_metric_or_unit) AS invalid_metric_or_unit,
           count(*) FILTER (WHERE wrong_key_or_id) AS wrong_key_or_id,
           count(*) FILTER (WHERE wrong_provenance) AS wrong_provenance,
           count(*) FILTER (WHERE wrong_timestamps) AS wrong_timestamps,
           (SELECT count(*) FROM (
               SELECT FROM bridge WHERE bridge_key IS NOT NULL GROUP BY bridge_key HAVING count(*) > 1
           ) duplicates) AS duplicate_keys,
           (SELECT count(*) FROM (
               SELECT FROM bridge WHERE linked_slot_key IS NOT NULL GROUP BY linked_slot_key HAVING count(*) > 1
           ) duplicates) AS duplicate_slots,
           count(*) FILTER (WHERE b.linked_slot_key IS NOT NULL AND r.bridge_key IS NULL) AS without_retained_value
    FROM bridge b
    LEFT JOIN retained r ON r.bridge_key = b.linked_slot_key
), catalog_counts AS (
    SELECT count(*) FILTER (WHERE metric_id IS NULL OR unit_id IS NULL) AS missing_mappings FROM catalog
)
SELECT jsonb_build_object(
    'migration', '20261118214000_ConsolidateLegacyVitalSigns',
    'result', CASE
        WHEN c.missing_mappings > 0 OR b.invalid_rows > 0 OR b.duplicate_keys > 0
             OR b.duplicate_slots > 0 THEN 'bridge_issues'
        WHEN r.values = 0 THEN 'no_retained_values'
        WHEN r.matched < r.values THEN 'retained_discrepancies'
        ELSE 'retained_values_match'
    END,
    'headers', to_jsonb(h) || jsonb_build_object('without_retained_values', h.total - h.with_retained_values),
    'retained', to_jsonb(r),
    'bridge', to_jsonb(b),
    'catalog_missing_mappings', c.missing_mappings,
    'metrics', (SELECT jsonb_agg(to_jsonb(m) ORDER BY m.code) FROM metrics m)
)
FROM header_counts h CROSS JOIN retained_counts r CROSS JOIN bridge_counts b CROSS JOIN catalog_counts c;

COMMIT;
