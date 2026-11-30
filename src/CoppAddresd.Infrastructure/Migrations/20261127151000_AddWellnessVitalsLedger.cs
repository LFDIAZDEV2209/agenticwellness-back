using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoppAddresd.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261127151000_AddWellnessVitalsLedger")]
public sealed class AddWellnessVitalsLedger : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE app.wellness_vital_readings (
                patient_id uuid NOT NULL REFERENCES app.patient_profiles(id) ON DELETE CASCADE,
                id uuid NOT NULL,
                metric varchar(20) NOT NULL CHECK (metric IN
                  ('heartRate', 'bloodPressure', 'oxygen', 'steps', 'sleep', 'weight', 'temperature', 'glucose')),
                value numeric NOT NULL CHECK (value BETWEEN -273.15 AND 1000000),
                diastolic numeric CHECK (diastolic > 0 AND diastolic < value),
                source varchar(20) NOT NULL CHECK (source IN ('manual', 'apple', 'watch', 'health-connect')),
                observed_at timestamptz NOT NULL,
                recorded_at timestamptz NOT NULL DEFAULT clock_timestamp(),
                device varchar(120),
                note varchar(600),
                CHECK ((metric = 'bloodPressure') = (diastolic IS NOT NULL)),
                PRIMARY KEY (patient_id, id)
            );
            CREATE INDEX ix_wellness_vitals_patient_observed_metric
                ON app.wellness_vital_readings (patient_id, observed_at DESC, metric);
            GRANT SELECT, INSERT, UPDATE (device, note) ON app.wellness_vital_readings TO app_user;

            -- Migración aditiva de lectura. Conserva las tablas e IDs originales y da
            -- visibilidad a futuras mediciones del ERP, Vita y clientes anteriores.
            CREATE FUNCTION app.read_wellness_vitals(uuid, timestamptz, timestamptz)
            RETURNS TABLE (id uuid, metric text, value numeric, diastolic numeric, source text,
              source_channel text, observed_at timestamptz, recorded_at timestamptz, device text, note text)
            LANGUAGE sql STABLE SET search_path = pg_catalog
            AS $read$
              WITH catalog(legacy_code, unit_code, vital) AS (VALUES
                ('heart_rate','bpm','heartRate'),
                ('systolic_bp','mmhg','bloodPressure'),
                ('diastolic_bp','mmhg','bloodPressure'),
                ('o2_saturation','pct','oxygen'),
                ('step_count','count','steps'),
                ('sleep_minutes','minutes','sleep'),
                ('weight','kg','weight'),
                ('temperature_c','celsius','temperature'),
                ('glucose_fasting','mg_dl','glucose')
              ), legacy AS MATERIALIZED (
                SELECT c.id, c.value, c.source, c.source_channel, c.observed_at, c.recorded_at,
                  c.batch_id, c.encounter_id, c.status, k.legacy_code, k.vital
                FROM app.clinical_measurements c
                JOIN app.measurement_metrics m ON m.id = c.metric_id
                JOIN app.unit_of_measures u ON u.id = c.unit_id
                JOIN catalog k ON k.legacy_code = m.code AND k.unit_code = u.code
                WHERE c.patient_id = $1 AND c.observed_at >= $2 AND c.observed_at < $3
                  AND c.status IN ('confirmed', 'superseded')
              ), pressure AS (
                SELECT *, row_number() OVER (
                  PARTITION BY legacy_code, observed_at, batch_id, encounter_id, source, source_channel, status
                  ORDER BY recorded_at, id
                ) AS pair_index
                FROM legacy WHERE vital = 'bloodPressure'
              )
              SELECT n.id, n.metric::text, n.value, n.diastolic, n.source::text,
                NULL::text, n.observed_at, n.recorded_at, n.device::text, n.note::text
              FROM app.wellness_vital_readings n
              WHERE n.patient_id = $1 AND n.observed_at >= $2 AND n.observed_at < $3
              UNION ALL
              SELECT l.id, l.vital, CASE WHEN l.vital = 'sleep' THEN l.value / 60 ELSE l.value END,
                NULL::numeric, l.source::text, l.source_channel::text, l.observed_at, l.recorded_at,
                NULL::text, NULL::text
              FROM legacy l WHERE l.vital <> 'bloodPressure' AND NOT (
                l.source = 'device' AND l.vital IN ('steps', 'sleep') AND EXISTS (
                  SELECT 1 FROM app.wellness_vital_readings n
                  WHERE n.patient_id = $1 AND n.metric = l.vital AND n.observed_at = l.observed_at
                    AND n.source IN ('apple', 'watch', 'health-connect')
                    AND abs(n.value - (CASE WHEN l.vital = 'sleep' THEN l.value / 60 ELSE l.value END)) < 0.00001
                )
              )
              UNION ALL
              SELECT s.id, 'bloodPressure', s.value, d.value, s.source::text, s.source_channel::text,
                s.observed_at, greatest(s.recorded_at, d.recorded_at), NULL::text, NULL::text
              FROM pressure s JOIN pressure d
                ON d.legacy_code = 'diastolic_bp' AND d.pair_index = s.pair_index
                AND d.observed_at = s.observed_at AND d.source = s.source AND d.status = s.status
                AND d.source_channel IS NOT DISTINCT FROM s.source_channel
                AND d.batch_id IS NOT DISTINCT FROM s.batch_id
                AND d.encounter_id IS NOT DISTINCT FROM s.encounter_id
              WHERE s.legacy_code = 'systolic_bp'
            $read$;
            REVOKE ALL ON FUNCTION app.read_wellness_vitals(uuid, timestamptz, timestamptz) FROM PUBLIC;
            GRANT EXECUTE ON FUNCTION app.read_wellness_vitals(uuid, timestamptz, timestamptz) TO app_user;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Impide que un rollback elimine capturas sincronizadas. Desplegar el binario
        // anterior dejando la migración aplicada cuando ya existan lecturas.
        migrationBuilder.Sql("""
            LOCK TABLE app.wellness_vital_readings IN ACCESS EXCLUSIVE MODE;
            DO $guard$
            BEGIN
                IF EXISTS (SELECT 1 FROM app.wellness_vital_readings) THEN
                    RAISE EXCEPTION 'No se puede retirar el registro de vitales con capturas persistidas';
                END IF;
            END
            $guard$;
            DROP FUNCTION app.read_wellness_vitals(uuid, timestamptz, timestamptz);
            DROP TABLE app.wellness_vital_readings;
            """);
    }
}
