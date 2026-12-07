"""Ejercita el informe AWA-152 con la migración real y PostgreSQL 16 desechable."""

import json
from pathlib import Path
import re
import subprocess
from textwrap import dedent
import time
import unittest
import uuid


HERE = Path(__file__).resolve().parent
FIXTURE = (HERE / "awa-152-vitals-fixture.sql").read_text(encoding="utf-8")
MIGRATION = "20261118214000_ConsolidateLegacyVitalSigns"
MIGRATION_FILE = HERE.parent.parent / "src/CoppAddresd.Infrastructure/Migrations" / f"{MIGRATION}.cs"
FIRST_VISIT = "00000000-0000-0000-0000-000000000101"
SECOND_VISIT = "00000000-0000-0000-0000-000000000102"
OTHER_PATIENT = "00000000-0000-0000-0000-000000000002"
AUDITOR = "awa152_qa_reader"
METRICS = {
    "weight": ("kg", 1), "height": ("cm", 1), "systolic_bp": ("mmhg", 1),
    "diastolic_bp": ("mmhg", 2), "heart_rate": ("bpm", 1),
    "temperature_c": ("celsius", 1), "o2_saturation": ("pct", 1),
}


def docker(*args, **kwargs):
    return subprocess.run(["docker", *args], encoding="utf-8", capture_output=True, timeout=30, **kwargs)


class VitalsReconciliationTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.report_sql = (HERE / "awa-152-vitals-reconciliation.sql").read_text(encoding="utf-8")
        up = MIGRATION_FILE.read_text(encoding="utf-8").split("protected override void Down", 1)[0]
        statements = re.findall(r'migrationBuilder\.Sql\("""\n(.*?)\n[^\S\n]*"""\);', up, re.DOTALL)
        if len(statements) != 1:
            raise RuntimeError("Cambió la forma del SQL de Up; actualizar el ensayo de la migración real")
        cls.up_sql = dedent(statements[0])
        cls.container = "awa152-fixture-" + uuid.uuid4().hex[:12]
        docker("run", "--detach", "--pull", "never", "--name", cls.container, "--network", "none",
               "--env", "POSTGRES_HOST_AUTH_METHOD=trust", "postgres:16-alpine", check=True)
        cls.addClassCleanup(docker, "rm", "--force", "--volumes", cls.container, check=True)
        for _ in range(60):
            # Durante initdb, el servidor temporal solo escucha en su socket local.
            if docker("exec", cls.container, "pg_isready", "-h", "127.0.0.1", "-U", "postgres").returncode == 0:
                break
            time.sleep(.2)
        else:
            raise RuntimeError("El PostgreSQL efímero no arrancó")
        cls.psql(f"CREATE ROLE app_user; CREATE ROLE {AUDITOR};")

    @classmethod
    def psql(cls, sql, *, database="postgres", succeeds=True):
        result = docker("exec", "-i", cls.container, "psql", "-X", "-qAt", "-U", "postgres", "-d", database,
                        "-v", "ON_ERROR_STOP=1", input=sql)
        if succeeds and result.returncode != 0:
            raise RuntimeError(result.stderr)
        return result

    def setUp(self):
        self.database = "fixture_" + uuid.uuid4().hex[:12]
        self.psql(f"CREATE DATABASE {self.database};")
        self.query(FIXTURE)

    def query(self, sql, *, succeeds=True):
        return self.psql(sql, database=self.database, succeeds=succeeds)

    def migrate(self):
        self.query(f'''
            BEGIN;
            {self.up_sql}
            INSERT INTO public."__EFMigrationsHistory" VALUES ('{MIGRATION}', '10.0.10');
            COMMIT;
        ''')

    def grant_read_only(self):
        self.query(f'''
            GRANT USAGE ON SCHEMA app TO {AUDITOR};
            GRANT SELECT ON ALL TABLES IN SCHEMA app TO {AUDITOR};
            GRANT SELECT ON public."__EFMigrationsHistory" TO {AUDITOR};
        ''')

    def report(self, *, as_auditor=False, succeeds=True):
        session = f"SET ROLE {AUDITOR};\n" if as_auditor else ""
        return self.query(session + self.report_sql, succeeds=succeeds)

    def test_actual_migration_matches_aggregate_inventory_as_select_only_role(self):
        self.migrate()
        self.grant_read_only()
        raw = self.report(as_auditor=True).stdout
        self.assertEqual(raw, self.report(as_auditor=True).stdout)
        self.assertNotRegex(raw, r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-|2026-01-01|synthetic-device|legacy-vitals:|73\.4|163\.5")
        report = json.loads(raw)
        self.assertEqual("retained_values_match", report["result"])
        self.assertEqual({"total": 3, "with_retained_values": 2, "without_retained_values": 1}, report["headers"])
        self.assertEqual({"values": 8, "matched": 8, "missing_key": 0, "different_value": 0,
                          "invalid_or_duplicate_key": 0}, report["retained"])
        self.assertEqual(0, report["catalog_missing_mappings"])
        self.assertEqual({"rows": 8, "invalid_rows": 0, "missing_header": 0, "wrong_patient": 0,
                          "invalid_metric_or_unit": 0, "wrong_key_or_id": 0, "wrong_provenance": 0,
                          "wrong_timestamps": 0, "duplicate_keys": 0, "duplicate_slots": 0,
                          "without_retained_value": 0}, report["bridge"])
        by_metric = {metric["code"]: metric for metric in report["metrics"]}
        self.assertEqual(len(METRICS), len(report["metrics"]))
        self.assertEqual(METRICS.keys(), by_metric.keys())
        for code, (unit, count) in METRICS.items():
            with self.subTest(metric=code):
                metric = by_metric[code]
                self.assertEqual(unit, metric["expected_unit"])
                self.assertEqual((count, count, count), (metric["retained_values"], metric["matched"], metric["bridge_rows"]))
                self.assertEqual((0, 0, 0), (metric["missing_key"], metric["different_value"],
                                            metric["invalid_or_duplicate_key"]))

    def test_reconciles_thousands_of_visits(self):
        self.query(f'''
            WITH patients AS (
                INSERT INTO app.patient_profiles (id)
                SELECT gen_random_uuid() FROM generate_series(1, 80)
                RETURNING id
            )
            INSERT INTO app.vital_signs (patient_id, measured_at, weight_kg, diastolic)
            SELECT id, '2026-01-01 12:00Z'::timestamptz - n * interval '1 day', 81.5,
                CASE WHEN n % 2 = 0 THEN 80 END
            FROM patients CROSS JOIN generate_series(1, 48) q(n);
            UPDATE app.vital_signs SET heart_rate = 79 WHERE id = '{SECOND_VISIT}';
        ''')
        self.migrate()
        report = json.loads(self.report().stdout)
        self.assertEqual("retained_values_match", report["result"])
        self.assertEqual(3843, report["headers"]["total"])
        self.assertEqual(5769, report["retained"]["matched"])
        self.assertEqual(5769, report["bridge"]["rows"])

    def test_compatibility_edits_are_retained_discrepancies_not_bridge_issues(self):
        self.migrate()
        self.query(f'''
            UPDATE app.vital_signs SET weight_kg = 74.9, measured_at = measured_at + interval '1 hour',
                created_at = created_at + interval '1 hour' WHERE id = '{FIRST_VISIT}';
            UPDATE app.vital_signs SET diastolic = NULL WHERE id = '{SECOND_VISIT}';
            INSERT INTO app.vital_signs (patient_id, measured_at, height_cm)
            VALUES ('{OTHER_PATIENT}', '2026-01-02 12:00Z', 174.2);
        ''')
        report = json.loads(self.report().stdout)
        self.assertEqual("retained_discrepancies", report["result"])
        self.assertEqual({"total": 4, "with_retained_values": 2, "without_retained_values": 2}, report["headers"])
        self.assertEqual({"values": 8, "matched": 6, "missing_key": 1, "different_value": 1,
                          "invalid_or_duplicate_key": 0}, report["retained"])
        self.assertEqual(0, report["bridge"]["invalid_rows"])
        self.assertEqual(8, report["bridge"]["rows"])
        self.assertEqual(1, report["bridge"]["without_retained_value"])

    def test_counts_structural_anomalies_without_legitimizing_duplicate_slots(self):
        self.migrate()
        self.query(f'''
            INSERT INTO app.clinical_measurements
                (patient_id, batch_id, metric_id, unit_id, value, observed_at, recorded_at, created_at, source, idempotency_key)
            SELECT '{OTHER_PATIENT}', batch_id, metric_id, unit_id, value, observed_at, recorded_at, created_at, source, idempotency_key
            FROM app.clinical_measurements WHERE idempotency_key = 'legacy-vitals:{FIRST_VISIT}:weight';
            INSERT INTO app.clinical_measurements
                (patient_id, batch_id, metric_id, unit_id, value, observed_at, recorded_at, created_at, source, idempotency_key)
            SELECT patient_id, batch_id, metric_id, unit_id, value, observed_at, recorded_at, created_at, source, idempotency_key || ':extra'
            FROM app.clinical_measurements WHERE idempotency_key = 'legacy-vitals:{FIRST_VISIT}:height';
            UPDATE app.clinical_measurements SET source = 'device', source_channel = 'device'
                WHERE idempotency_key = 'legacy-vitals:{FIRST_VISIT}:systolic_bp';
            UPDATE app.clinical_measurements SET recorded_at = recorded_at + interval '1 minute'
                WHERE idempotency_key = 'legacy-vitals:{FIRST_VISIT}:diastolic_bp';
            UPDATE app.clinical_measurements SET batch_id = gen_random_uuid()
                WHERE idempotency_key = 'legacy-vitals:{FIRST_VISIT}:heart_rate';
            UPDATE app.clinical_measurements SET unit_id = (SELECT id FROM app.unit_of_measures WHERE code = 'bpm')
                WHERE idempotency_key = 'legacy-vitals:{FIRST_VISIT}:o2_saturation';
            UPDATE app.clinical_measurements SET idempotency_key = NULL
                WHERE idempotency_key = 'legacy-vitals:{FIRST_VISIT}:temperature_c';
        ''')
        report = json.loads(self.report().stdout)
        self.assertEqual("bridge_issues", report["result"])
        bridge = report["bridge"]
        self.assertEqual(10, bridge["rows"])
        self.assertGreaterEqual(bridge["invalid_rows"], 7)
        for key in ("missing_header", "wrong_patient", "invalid_metric_or_unit", "wrong_key_or_id", "wrong_provenance",
                    "wrong_timestamps", "duplicate_keys", "duplicate_slots"):
            with self.subTest(issue=key):
                self.assertGreaterEqual(bridge[key], 1)
        self.assertGreaterEqual(report["retained"]["invalid_or_duplicate_key"], 1)

    def test_missing_catalog_mapping_is_an_issue(self):
        self.migrate()
        self.query("UPDATE app.unit_of_measures SET code = 'missing-celsius' WHERE code = 'celsius';")
        report = json.loads(self.report().stdout)
        self.assertEqual("bridge_issues", report["result"])
        self.assertEqual(1, report["catalog_missing_mappings"])

    def test_new_compatible_rows_do_not_create_a_retained_baseline(self):
        self.migrate()
        self.query(f'''
            DELETE FROM app.vital_signs WHERE id IN ('{FIRST_VISIT}', '{SECOND_VISIT}');
            INSERT INTO app.vital_signs (patient_id, measured_at, weight_kg)
            VALUES ('{OTHER_PATIENT}', '2026-01-02 12:00Z', 74.9);
        ''')
        report = json.loads(self.report().stdout)
        self.assertEqual("no_retained_values", report["result"])
        self.assertEqual(0, report["retained"]["values"])
        self.assertEqual(1, report["bridge"]["rows"])

    def test_missing_migration_fails_with_no_report(self):
        for schema_applied in (False, True):
            with self.subTest(schema_applied=schema_applied):
                if schema_applied:
                    self.migrate()
                    self.query(f'''DELETE FROM public."__EFMigrationsHistory" WHERE "MigrationId" = '{MIGRATION}';''')
                result = self.report(succeeds=False)
                self.assertNotEqual(0, result.returncode)
                self.assertEqual("", result.stdout.strip())

    def test_filtered_role_fails_instead_of_reporting_clean_counts(self):
        self.migrate()
        self.grant_read_only()
        self.query(f'''
            ALTER TABLE app.clinical_measurements ENABLE ROW LEVEL SECURITY;
            CREATE POLICY only_some_vitals ON app.clinical_measurements FOR SELECT TO {AUDITOR}
                USING (patient_id = '{OTHER_PATIENT}');
        ''')
        result = self.report(as_auditor=True, succeeds=False)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("row-level security", result.stderr)
        self.assertEqual("", result.stdout.strip())


if __name__ == "__main__":
    unittest.main()
