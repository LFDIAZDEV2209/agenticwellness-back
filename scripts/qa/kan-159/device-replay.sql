\set ON_ERROR_STOP on
BEGIN;
DO $$
BEGIN
  IF current_database() NOT IN ('copp_review_kan159', 'copp_review_kan159_reconcile') THEN
    RAISE EXCEPTION 'Base local desechable requerida';
  END IF;
END $$;
-- En un clúster inicializado para QA, las tablas clínicas existentes se
-- crean bajo postgres sin los privilegios por defecto del rol de producción.
GRANT SELECT ON app.clinical_measurements, app.measurement_metrics, app.unit_of_measures TO app_user;
SET LOCAL ROLE app_user;
INSERT INTO app.wellness_vital_readings
  (patient_id,id,metric,value,source,observed_at,device,note)
VALUES ('11111111-0000-4111-8111-111111111111','33333333-3333-4333-8333-333333333390',
  'steps',4200,'apple','2026-11-26T20:13:04Z','QA', 'Nota de prueba');
DO $$
DECLARE
  person constant uuid := '11111111-0000-4111-8111-111111111111';
BEGIN
  IF (SELECT count(*) FROM app.read_wellness_vitals(person, '2026-11-26T20:13:04Z', '2026-11-26T20:13:05Z')
      WHERE metric='steps' AND source='apple' AND value=4200 AND device='QA') <> 1
    OR EXISTS (SELECT 1 FROM app.read_wellness_vitals(person, '2026-11-26T20:13:04Z', '2026-11-26T20:13:05Z')
      WHERE metric='steps' AND source='device') THEN
    RAISE EXCEPTION 'No se prefirió el origen conocido al alias legado idéntico';
  END IF;
END $$;
UPDATE app.wellness_vital_readings SET device=NULL,note=NULL
  WHERE patient_id='11111111-0000-4111-8111-111111111111' AND id='33333333-3333-4333-8333-333333333390';
DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM app.wellness_vital_readings WHERE
    patient_id='11111111-0000-4111-8111-111111111111'
    AND id='33333333-3333-4333-8333-333333333390' AND device IS NULL AND note IS NULL) THEN
    RAISE EXCEPTION 'No se anonimizaron los metadatos';
  END IF;
  RAISE NOTICE 'Repetición de dispositivo y permisos de anonimización OK';
END $$;
ROLLBACK;
