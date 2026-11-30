\set ON_ERROR_STOP on
BEGIN;
DO $$
BEGIN
  IF current_database() <> 'copp_review_kan159' THEN
    RAISE EXCEPTION 'Base local desechable requerida';
  END IF;
END $$;

INSERT INTO auth."Users" ("Id","FirstName","LastName","IsActive","CreatedAt","EmailConfirmed",
  "PhoneNumberConfirmed","TwoFactorEnabled","LockoutEnabled","AccessFailedCount")
SELECT id, 'Paciente', 'QA', true, now(), true, false, false, false, 0
FROM unnest(ARRAY['11111111-1111-4111-8111-111111111111',
                  '22222222-2222-4222-8222-222222222222']::uuid[]) id
ON CONFLICT ("Id") DO NOTHING;

INSERT INTO app.patient_profiles (id,user_id,first_name,last_name,document_number,status,timezone)
VALUES
 ('11111111-0000-4111-8111-111111111111','11111111-1111-4111-8111-111111111111','Paciente','QA','159101','Activo','America/Bogota'),
 ('22222222-0000-4222-8222-222222222222','22222222-2222-4222-8222-222222222222','Otra','QA','159102','Activo','America/Bogota')
ON CONFLICT (id) DO NOTHING;

WITH fixture(id, code, value, source, channel) AS (
  VALUES ('33333333-3333-4333-8333-333333333333'::uuid,'weight',83.25,'patient','app_manual'),
         ('33333333-3333-4333-8333-333333333334'::uuid,'systolic_bp',118,'professional','professional'),
         ('33333333-3333-4333-8333-333333333335'::uuid,'diastolic_bp',78,'professional','professional'),
         ('33333333-3333-4333-8333-333333333336'::uuid,'sleep_minutes',450,'device',NULL),
         ('33333333-3333-4333-8333-333333333337'::uuid,'step_count',4200,'device',NULL),
         ('33333333-3333-4333-8333-333333333338'::uuid,'temperature_c',36.6,'legacy',NULL)
)
INSERT INTO app.clinical_measurements (id,patient_id,metric_id,unit_id,value,source,source_channel,
    status,observed_at,recorded_at,created_at,reported_by,notes)
SELECT f.id,p.id,m.id,m.default_unit_id,f.value,f.source,f.channel,'confirmed',
    '2026-11-26 20:13:04Z','2026-11-26 20:14:00Z','2026-11-26 20:14:00Z',
    CASE WHEN f.channel='app_manual' THEN 'patient' ELSE NULL END,'Nota clínica de prueba que no se publica'
FROM fixture f JOIN app.measurement_metrics m ON m.code=f.code
JOIN app.patient_profiles p ON p.user_id='11111111-1111-4111-8111-111111111111'
ON CONFLICT (id) DO NOTHING;

INSERT INTO app.clinical_measurements (id,patient_id,metric_id,unit_id,value,source,source_channel,status,
    observed_at,recorded_at,created_at)
SELECT '33333333-3333-4333-8333-333333333399',p.id,m.id,m.default_unit_id,83.25,'patient','app_manual','confirmed',
    '2026-11-26 20:13:04Z','2026-11-26 20:14:00Z','2026-11-26 20:14:00Z'
FROM app.patient_profiles p CROSS JOIN app.measurement_metrics m
WHERE p.email='kan159@example.test' AND m.code='weight'
ON CONFLICT (id) DO NOTHING;
COMMIT;
