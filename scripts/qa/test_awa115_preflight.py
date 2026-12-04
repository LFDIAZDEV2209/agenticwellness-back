"""Ensayo AWA-115 con PostgreSQL efímero, sin red ni volúmenes compartidos."""

import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import unittest
import uuid

from compare_awa115_reports import compare


HERE = Path(__file__).resolve().parent
PREFLIGHT = (HERE / "awa-115-preflight.sql").read_text(encoding="utf-8")
FIXTURE = (HERE / "awa-115-preflight-fixture.sql").read_text(encoding="utf-8")


def docker(*args, **kwargs):
    return subprocess.run(["docker", *args], encoding="utf-8", capture_output=True, timeout=30, **kwargs)


class PreflightTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        name = "awa115-fixture-" + uuid.uuid4().hex[:12]
        started = docker(
            "run", "--detach", "--pull", "never", "--name", name, "--network", "none",
            "--env", "POSTGRES_HOST_AUTH_METHOD=trust", "postgres:18-alpine", check=True,
        )
        cls.container = started.stdout.strip()
        if not re.fullmatch(r"[a-f0-9]{64}", cls.container):
            raise RuntimeError("Docker no devolvió el identificador del contenedor de pruebas")
        cls.addClassCleanup(docker, "rm", "--force", "--volumes", cls.container, check=True)
        for _ in range(50):
            ready = docker("exec", cls.container, "pg_isready", "-h", "127.0.0.1", "-U", "postgres")
            if ready.returncode == 0:
                break
            time.sleep(.2)
        else:
            raise RuntimeError("El PostgreSQL efímero no arrancó")
        cls.psql(FIXTURE)

    @classmethod
    def psql(cls, sql, *, succeeds=True):
        result = docker(
            "exec", "-i", cls.container, "psql", "-X", "-qAt", "-U", "postgres",
            "-v", "ON_ERROR_STOP=1", input=sql,
        )
        if succeeds and result.returncode != 0:
            raise RuntimeError(result.stderr)
        return result

    def test_checkpoints_report_coverage_without_sensitive_values(self):
        raw = self.psql(PREFLIGHT).stdout
        report = json.loads(raw)
        self.assertEqual(raw, self.psql(PREFLIGHT).stdout)
        self.assertNotRegex(raw, r"@|synthetic-|00000000-0000-0000-0000-")
        self.assertEqual({
            "profile_unavailable": 1,
            "identity_needs_review": 3,
            "canonical_person_missing": 1,
            "canonical_screening_missing": 1,
            "latest_screening_incomplete": 1,
            "current_receipt_pair_not_observed": 1,
            "latest_screening_review_not_approved": 1,
            "requires_runtime_validation": 1,
        }, report["active_83w_replan_checkpoint"])
        self.assertEqual({"no_canonical_goal": 5, "lose_weight": 1, "gain_muscle": 1, "tone": 3},
                         report["active_83w_goal_coverage"])
        self.assertEqual(62, report["legacy"]["xp"]["total_amount"])
        self.assertEqual(62, report["legacy"]["xp"]["total_patient_legacy_balance"])
        self.assertEqual(14, report["legacy"]["streak"]["total_longest"])
        self.assertEqual(2, report["identity"]["active_unlinked_profiles_with_auth_email_candidate"])
        self.assertEqual(1, report["identity"]["active_profile_candidate_email_groups"])
        self.assertEqual(1, report["identity"]["active_links_without_auth_key"])
        self.assertEqual(0, report["canonical"]["consent_owner_mismatches"])

    def test_aggregate_reports_detect_source_history_change_and_document_rollback(self):
        baseline = json.loads(self.psql(PREFLIGHT).stdout)
        self.psql("INSERT INTO app.person VALUES (app.fixture_id(3), 'Tone');")
        try:
            additive = json.loads(self.psql(PREFLIGHT).stdout)
            self.assertTrue(compare(baseline, additive, "additive")["aggregate_checks_passed"])
            self.assertFalse(compare(baseline, additive, "rollback")["aggregate_checks_passed"])
            self.assertEqual(
                {"before": 5, "after": 6}, compare(baseline, additive, "additive")["changes"]["canonical.person"],
            )
            self.psql("UPDATE app.xp_ledger SET amount = 41 WHERE amount = 40;")
            try:
                damaged = json.loads(self.psql(PREFLIGHT).stdout)
                self.assertEqual(["legacy.xp.total_amount"], compare(baseline, damaged, "additive")["failures"])
            finally:
                self.psql("UPDATE app.xp_ledger SET amount = 40 WHERE amount = 41;")
        finally:
            self.psql("DELETE FROM app.person WHERE patient_id = app.fixture_id(3);")
        observed = json.loads(self.psql(PREFLIGHT).stdout)
        self.assertTrue(compare(baseline, observed, "rollback")["aggregate_checks_passed"])

    def test_wrong_owner_and_consent_locale_are_not_eligibility_evidence(self):
        self.psql("UPDATE app.legal_document_acceptances SET user_id = app.fixture_id(102) WHERE id = app.fixture_id(912);")
        try:
            report = json.loads(self.psql(PREFLIGHT).stdout)
            self.assertEqual(1, report["canonical"]["consent_owner_mismatches"])
            self.assertEqual(2, report["active_83w_replan_checkpoint"]["current_receipt_pair_not_observed"])
        finally:
            self.psql("UPDATE app.legal_document_acceptances SET user_id = app.fixture_id(101) WHERE id = app.fixture_id(912);")
        self.psql("UPDATE app.legal_document_acceptances SET locale = 'en' WHERE id = app.fixture_id(912);")
        try:
            report = json.loads(self.psql(PREFLIGHT).stdout)
            self.assertEqual(2, report["active_83w_replan_checkpoint"]["current_receipt_pair_not_observed"])
        finally:
            self.psql("UPDATE app.legal_document_acceptances SET locale = 'es' WHERE id = app.fixture_id(912);")

    def test_rls_filtered_role_fails_instead_of_reporting_zero(self):
        result = self.psql("SET ROLE fixture_limited;\n" + PREFLIGHT, succeeds=False)
        self.assertNotEqual(0, result.returncode)
        self.assertEqual("", result.stdout)
        self.assertIn("row-level security policy", result.stderr)

    def test_same_named_index_on_wrong_column_is_not_ready(self):
        self.psql('DROP INDEX auth."UX_Users_NormalizedEmail"; CREATE UNIQUE INDEX "UX_Users_NormalizedEmail" ON auth."Users" ("Id");')
        try:
            observed = json.loads(self.psql(PREFLIGHT).stdout)
            self.assertFalse(observed["identity"]["auth_normalized_email_unique_index_ready"])
        finally:
            self.psql('DROP INDEX auth."UX_Users_NormalizedEmail"; CREATE UNIQUE INDEX "UX_Users_NormalizedEmail" '
                      'ON auth."Users" ("NormalizedEmail") WHERE "NormalizedEmail" IS NOT NULL;')

    def test_comparator_cli_rejects_malformed_input(self):
        with tempfile.TemporaryDirectory() as folder:
            file = Path(folder) / "report.json"
            file.write_text('{"email":"patient1@example.invalid"}', encoding="utf-8")
            result = subprocess.run(
                [sys.executable, "-X", "utf8", str(HERE / "compare_awa115_reports.py"), "--mode", "rollback", str(file), str(file)],
                encoding="utf-8", capture_output=True, timeout=5,
            )
        self.assertEqual(2, result.returncode)
        self.assertNotIn("patient1", result.stderr)


if __name__ == "__main__":
    unittest.main(verbosity=2)
