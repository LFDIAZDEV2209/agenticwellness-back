\set ON_ERROR_STOP on
BEGIN;
SET TRANSACTION READ ONLY;
DO $$
DECLARE
  person constant uuid := '11111111-0000-4111-8111-111111111111';
  observed constant timestamptz := '2026-11-26T20:13:04Z';
  expected_ids constant uuid[] := ARRAY[
    '33333333-3333-4333-8333-333333333333','33333333-3333-4333-8333-333333333334',
    '33333333-3333-4333-8333-333333333336','33333333-3333-4333-8333-333333333337',
    '33333333-3333-4333-8333-333333333338'
  ]::uuid[];
  reconciled integer;
BEGIN
  IF current_database() NOT IN ('copp_review_kan159', 'copp_review_kan159_reconcile') THEN
    RAISE EXCEPTION 'Se requiere la base de ensayo local';
  END IF;
  IF (SELECT count(*) FROM app.clinical_measurements c
      WHERE c.patient_id = person AND c.observed_at = observed
        AND c.id = ANY(expected_ids || '33333333-3333-4333-8333-333333333335'::uuid)) <> 6 THEN
    RAISE EXCEPTION 'Falta una fila clínica original';
  END IF;

  WITH expected(id, metric, value, diastolic, source, channel) AS (
    VALUES (expected_ids[1], 'weight', 83.25::numeric, NULL::numeric, 'patient', 'app_manual'),
           (expected_ids[2], 'bloodPressure', 118, 78, 'professional', 'professional'),
           (expected_ids[3], 'sleep', 7.5, NULL, 'device', NULL),
           (expected_ids[4], 'steps', 4200, NULL, 'device', NULL),
           (expected_ids[5], 'temperature', 36.6, NULL, 'legacy', NULL)
  )
  SELECT count(*) INTO reconciled
  FROM app.read_wellness_vitals(person, observed, observed + interval '1 second') a
  JOIN expected x ON x.id = a.id AND x.metric = a.metric AND x.value = a.value
    AND x.diastolic IS NOT DISTINCT FROM a.diastolic AND x.source = a.source
    AND x.channel IS NOT DISTINCT FROM a.source_channel
  WHERE a.observed_at = observed AND a.note IS NULL AND a.device IS NULL;
  IF reconciled <> 5 THEN
    RAISE EXCEPTION 'Reconciliación incompleta: %/5', reconciled;
  END IF;

  IF EXISTS (SELECT 1 FROM app.read_wellness_vitals(
      '22222222-0000-4222-8222-222222222222', observed, observed + interval '1 second')) THEN
    RAISE EXCEPTION 'Una cuenta ajena recibió históricos';
  END IF;
  RAISE NOTICE 'Reconciliación OK: 6 originales preservados, 5 vitales canónicos, origen y fecha sin cambios';
END $$;
COMMIT;
