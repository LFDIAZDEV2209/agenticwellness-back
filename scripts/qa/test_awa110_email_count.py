"""Prueba el conteo AWA-110 con PostgreSQL 16 efímero y datos sintéticos."""

from pathlib import Path
import subprocess
import time
import unittest
import uuid


REPORT = Path(__file__).with_name("awa-110-email-count-readonly.sql").read_text(encoding="utf-8")
FIXTURE = """
CREATE SCHEMA auth;
CREATE SCHEMA app;
CREATE TABLE auth."Applications" ("Id" int PRIMARY KEY, "Code" text NOT NULL);
CREATE TABLE auth."Users" (
    "Id" int PRIMARY KEY, "Email" text, "EmailConfirmed" boolean NOT NULL DEFAULT false,
    "PasswordHash" text, "IsActive" boolean NOT NULL DEFAULT true,
    "DeletionRequestedAt" timestamptz, "PurgedAt" timestamptz
);
CREATE TABLE auth."UserApplications" ("UserId" int, "ApplicationId" int, "IsSuspended" boolean);
CREATE TABLE app.patient_profiles (user_id int PRIMARY KEY, status text NOT NULL);
INSERT INTO auth."Applications" VALUES (1, 'app');
INSERT INTO auth."Users" ("Id", "Email", "EmailConfirmed")
VALUES (1, NULL, false), (2, NULL, false), (3, 'synthetic@example.test', true);
INSERT INTO auth."UserApplications" VALUES (1, 1, false), (2, 1, false), (3, 1, false);
INSERT INTO app.patient_profiles VALUES (1, 'Activo'), (2, 'Inactivo'), (3, 'Activo');
CREATE ROLE fixture_full_reader BYPASSRLS;
CREATE ROLE fixture_filtered_reader;
GRANT USAGE ON SCHEMA auth, app TO fixture_full_reader, fixture_filtered_reader;
GRANT SELECT ON ALL TABLES IN SCHEMA auth, app TO fixture_full_reader, fixture_filtered_reader;
ALTER TABLE app.patient_profiles ENABLE ROW LEVEL SECURITY;
ALTER TABLE app.patient_profiles FORCE ROW LEVEL SECURITY;
CREATE POLICY fixture_scope ON app.patient_profiles FOR SELECT TO fixture_filtered_reader
USING (user_id <> 2);
"""


def docker(*args, **kwargs):
    return subprocess.run(["docker", *args], encoding="utf-8", capture_output=True, timeout=30, **kwargs)


class EmailCountTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.container = "awa110-fixture-" + uuid.uuid4().hex[:12]
        docker("run", "--detach", "--pull", "never", "--name", cls.container, "--network", "none",
               "--env", "POSTGRES_HOST_AUTH_METHOD=trust", "postgres:16-alpine", check=True)
        cls.addClassCleanup(docker, "rm", "--force", "--volumes", cls.container, check=True)
        for _ in range(60):
            if docker("exec", cls.container, "pg_isready", "-h", "127.0.0.1", "-U", "postgres").returncode == 0:
                break
            time.sleep(.2)
        else:
            raise RuntimeError("El PostgreSQL efímero no arrancó")
        cls.psql(FIXTURE, check=True)

    @classmethod
    def psql(cls, sql, *, check=False):
        return docker("exec", "-i", cls.container, "psql", "-X", "-qAt", "-U", "postgres",
                      "-v", "ON_ERROR_STOP=1", input=sql, check=check)

    def test_full_read_only_role_gets_aggregate_only_and_excludes_inactive_profile(self):
        result = self.psql("SET ROLE fixture_full_reader;\n" + REPORT, check=True)
        rows = result.stdout.splitlines()
        self.assertEqual({
            "total_activos|3", "bloqueados_inactivo|1", "sin_email|1", "email_confirmado|1",
            "sin_clave_email_sin_confirmar_(elegible_reset)|0", "con_clave_email_sin_confirmar_(sin_reset)|0",
            "sin_clave_total|2", "t|t",
        }, set(rows))
        self.assertEqual(8, len(rows))

    def test_filtered_role_fails_before_any_count(self):
        result = self.psql("SET ROLE fixture_filtered_reader;\n" + REPORT)
        self.assertNotEqual(0, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertIn('row-level security policy for table "patient_profiles"', result.stderr)
