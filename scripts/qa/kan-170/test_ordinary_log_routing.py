"""Preflight de destinos nuevos. Datos sintéticos y sin llamadas a AWS."""
import copy
import json
from pathlib import Path
import subprocess
import tempfile
import unittest

from cloud_retention_review import assess
from test_cloud_retention_review import evidence


ACCOUNT = "999999999999"
TASK = f"arn:aws:ecs:us-east-2:{ACCOUNT}:task-definition/synthetic-api:14"
SOURCE = "/ecs/app"
DESTINATION = "/ecs/synthetic-api-ordinary"
AUDIT = "/ecs/synthetic-audit"


def manifest():
    data = evidence()
    data["logGroups"] += [{"logGroupName": DESTINATION, "retentionInDays": 30},
                          {"logGroupName": AUDIT, "retentionInDays": 365}]
    data["activeGroups"].append(AUDIT)
    data["ordinaryLogRouting"] = {
        "inventoryReference": "evidence:synthetic-inventory",
        "authPilotReference": "jira:KAN-170/10510",
        "protectedGroups": [AUDIT],
        "routes": [{
            "service": "synthetic-api",
            "taskDefinitionArn": TASK,
            "container": "api",
            "logDriver": "awslogs",
            "logRegion": "us-east-2",
            "currentGroup": SOURCE,
            "destinationGroup": DESTINATION,
            "destinationStreamCount": 0,
            "classificationReference": "evidence:synthetic-reviewed",
        }],
    }
    return data


class OrdinaryLogRoutingTests(unittest.TestCase):
    def test_reports_a_ready_review_without_changing_legacy_assessment_or_echoing_review(self):
        data = manifest()
        unchanged = copy.deepcopy(data)
        report = assess(data, ACCOUNT)
        self.assertEqual(data, unchanged)
        self.assertEqual(report["ordinaryLogRoutes"], [{
            "service": "synthetic-api", "container": "api", "currentGroup": SOURCE,
            "destinationGroup": DESTINATION, "status": "ready_for_change_review", "blockers": [],
        }])
        self.assertNotIn("synthetic-reviewed", json.dumps(report))
        self.assertNotIn(TASK, json.dumps(report))
        self.assertEqual(next(row["status"] for row in report["logs"] if row["resource"] == f"logs:{SOURCE}"),
                         "requires_review")
        self.assertNotIn("ordinaryLogRoutes", assess(evidence(), ACCOUNT))

    def test_never_reuses_a_historical_active_or_protected_group(self):
        for target, blocker in ((SOURCE, "destination_not_separate"),
                                ("/ecs/mixed", "destination_has_active_consumer"),
                                (AUDIT, "destination_protected")):
            data = manifest()
            data["ordinaryLogRouting"]["routes"][0]["destinationGroup"] = target
            row, = assess(data, ACCOUNT)["ordinaryLogRoutes"]
            self.assertEqual(row["status"], "blocked")
            self.assertIn(blocker, row["blockers"])

    def test_requires_verified_capture_classification_clean_destination_and_effective_retention(self):
        for marker, value, blocker in (
            ("inventoryReference", None, "inventory_not_verified"),
            ("authPilotReference", None, "pilot_not_verified"),
            ("classificationReference", None, "classification_unverified"),
            ("destinationStreamCount", None, "destination_emptiness_unverified"),
            ("destinationStreamCount", True, "destination_emptiness_unverified"),
            ("destinationStreamCount", 1, "destination_not_empty"),
            ("taskDefinitionArn", TASK.replace(ACCOUNT, "123456789012"), "unsupported_task_scope"),
            ("logRegion", "us-west-2", "unsupported_task_scope"),
            ("logDriver", "awsfirelens", "unsupported_log_driver"),
            ("currentGroup", "/ecs/inactive", "current_group_not_observed_active"),
        ):
            with self.subTest(marker=marker, value=value):
                data = manifest()
                routing = data["ordinaryLogRouting"]
                (routing if marker in routing else routing["routes"][0])[marker] = value
                row, = assess(data, ACCOUNT)["ordinaryLogRoutes"]
                self.assertEqual(row["status"], "blocked")
                self.assertIn(blocker, row["blockers"])
        for overrides, blocker in ((None, "destination_override_unverified"),
                                   ({DESTINATION: 30}, "destination_managed_by_account")):
            data = manifest()
            data["logPolicyOverrides"] = overrides
            row, = assess(data, ACCOUNT)["ordinaryLogRoutes"]
            self.assertIn(blocker, row["blockers"])

    def test_duplicate_candidates_and_unknown_destinations_stay_blocked(self):
        data = manifest()
        second = copy.deepcopy(data["ordinaryLogRouting"]["routes"][0])
        second["destinationGroup"] = "/ecs/missing"
        data["ordinaryLogRouting"]["routes"].append(second)
        missing, observed = assess(data, ACCOUNT)["ordinaryLogRoutes"]
        self.assertEqual(missing["blockers"], ["candidate_identity_duplicated", "destination_group_not_observed"])
        self.assertEqual(observed["blockers"], ["candidate_identity_duplicated"])

    def test_cli_rejects_structurally_invalid_optional_inventory(self):
        data = manifest()
        data["ordinaryLogRouting"]["routes"][0]["destinationGroup"] = ""
        cli = Path(__file__).with_name("cloud_retention_review.py")
        with tempfile.TemporaryDirectory() as work:
            path = Path(work) / "private.json"
            path.write_text(json.dumps(data), encoding="utf-8")
            result = subprocess.run(["python3", str(cli), "--account", ACCOUNT, "--evidence", str(path)],
                                    text=True, capture_output=True, check=False)
        self.assertEqual(result.returncode, 2, result.stderr)
        self.assertEqual(json.loads(result.stdout), {"error": "invalid_or_incomplete_evidence"})
        self.assertEqual(result.stderr, "")

    def test_refuses_incorrect_retention_and_shared_new_destination(self):
        data = manifest()
        data["logGroups"][-2]["retentionInDays"] = 90
        second = copy.deepcopy(data["ordinaryLogRouting"]["routes"][0])
        second["taskDefinitionArn"] = TASK.replace("api", "worker")
        second["service"] = "synthetic-worker"
        second["container"] = "worker"
        data["ordinaryLogRouting"]["routes"].append(second)
        for row in assess(data, ACCOUNT)["ordinaryLogRoutes"]:
            self.assertEqual(row["blockers"], ["destination_shared_by_candidates", "destination_retention_not_30_days"])


if __name__ == "__main__":
    unittest.main()
