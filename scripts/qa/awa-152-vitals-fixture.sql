-- Subconjunto del esquema anterior a la consolidación; solo datos sintéticos.
CREATE SCHEMA app;
CREATE TABLE public."__EFMigrationsHistory" (
    "MigrationId" varchar(150) PRIMARY KEY, "ProductVersion" varchar(32) NOT NULL
);
CREATE TABLE app.patient_profiles (id uuid PRIMARY KEY);
CREATE TABLE app.unit_of_measures (id uuid PRIMARY KEY DEFAULT gen_random_uuid(), code varchar(50) UNIQUE NOT NULL);
CREATE TABLE app.measurement_metrics (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(), code varchar(50) UNIQUE NOT NULL,
    default_unit_id uuid NOT NULL REFERENCES app.unit_of_measures (id)
);
CREATE TABLE app.vital_signs (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(), patient_id uuid NOT NULL REFERENCES app.patient_profiles (id),
    measured_at timestamptz NOT NULL, created_at timestamptz NOT NULL DEFAULT now(),
    weight_kg numeric(6,1), height_cm numeric(6,1), systolic integer, diastolic integer,
    heart_rate integer, temperature_c numeric(4,1), o2_saturation integer
);
CREATE TABLE app.clinical_measurements (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(), patient_id uuid NOT NULL REFERENCES app.patient_profiles (id),
    batch_id uuid, metric_id uuid NOT NULL REFERENCES app.measurement_metrics (id),
    unit_id uuid NOT NULL REFERENCES app.unit_of_measures (id), value numeric(12,2) NOT NULL,
    observed_at timestamptz NOT NULL, recorded_at timestamptz NOT NULL DEFAULT now(),
    created_at timestamptz NOT NULL DEFAULT now(), source varchar(20) NOT NULL, source_key text,
    status varchar(24) NOT NULL DEFAULT 'confirmed', idempotency_key text, reported_by varchar(16),
    source_channel varchar(24)
);
CREATE UNIQUE INDEX ux_clinical_measurements_patient_idempotency
    ON app.clinical_measurements (patient_id, idempotency_key) WHERE idempotency_key IS NOT NULL;

INSERT INTO app.unit_of_measures (code) VALUES ('kg'), ('cm'), ('mmhg'), ('bpm'), ('celsius'), ('pct');
INSERT INTO app.measurement_metrics (code, default_unit_id)
SELECT m.code, u.id FROM (VALUES
    ('weight', 'kg'), ('height', 'cm'), ('systolic_bp', 'mmhg'), ('diastolic_bp', 'mmhg'),
    ('heart_rate', 'bpm'), ('temperature_c', 'celsius'), ('o2_saturation', 'pct')
) AS m(code, unit_code) JOIN app.unit_of_measures u ON u.code = m.unit_code;

INSERT INTO app.patient_profiles (id) VALUES
    ('00000000-0000-0000-0000-000000000001'), ('00000000-0000-0000-0000-000000000002');
INSERT INTO app.vital_signs (
    id, patient_id, measured_at, created_at, weight_kg, height_cm, systolic, diastolic, heart_rate,
    temperature_c, o2_saturation
) VALUES
    ('00000000-0000-0000-0000-000000000101', '00000000-0000-0000-0000-000000000001',
     '2026-01-01 12:00Z', '2026-01-01 12:10Z', 73.4, 163.5, 121, 80, 75, 36.6, 97),
    ('00000000-0000-0000-0000-000000000102', '00000000-0000-0000-0000-000000000001',
     '2026-01-01 12:00Z', '2026-01-01 12:20Z', NULL, NULL, NULL, 78, NULL, NULL, NULL),
    ('00000000-0000-0000-0000-000000000103', '00000000-0000-0000-0000-000000000002',
     '2026-01-01 13:00Z', '2026-01-01 13:10Z', NULL, NULL, NULL, NULL, NULL, NULL, NULL);

-- Coincide en lote, paciente y métrica, pero es una lectura independiente del puente.
INSERT INTO app.clinical_measurements (
    patient_id, batch_id, metric_id, unit_id, value, observed_at, source, idempotency_key,
    reported_by, source_channel
)
SELECT '00000000-0000-0000-0000-000000000001', '00000000-0000-0000-0000-000000000101',
       id, default_unit_id, 67, '2026-01-01 12:00Z', 'device', 'synthetic-device', 'device', 'device'
FROM app.measurement_metrics WHERE code = 'heart_rate';
