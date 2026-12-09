import json
from pathlib import Path
import subprocess
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "ecs-auth-password-reset-ses.jq"
ROLE = "arn:aws:iam::933629770820:role/cooppadresd-auth-password-reset-ses"


class PasswordResetTaskDefinitionTests(unittest.TestCase):
    def setUp(self):
        self.task = {"family": "agenticwellness-auth", "containerDefinitions": [{
            "name": "auth", "environment": [{"name": "Email__Provider", "value": "Smtp"}],
            "secrets": [{"name": "Email__SmtpPassword", "valueFrom": "existing-reference"}],
        }]}

    def run_filter(self, transport, check=True, activation=None, general=None):
        extra = [] if activation is None else ["--arg", "activation", activation]
        extra += [] if general is None else ["--arg", "general", general]
        return subprocess.run(
            ["jq", "-ce", "--arg", "transport", transport, *extra, "-f", str(SCRIPT)],
            input=json.dumps(self.task), text=True, capture_output=True, check=check,
        )

    def test_ses_sets_dedicated_role_without_changing_general_mail(self):
        rendered = json.loads(self.run_filter("Ses").stdout)
        container = rendered["containerDefinitions"][0]
        environment = {item["name"]: item["value"] for item in container["environment"]}
        self.assertEqual(rendered["taskRoleArn"], ROLE)
        self.assertEqual(environment, {"Email__Provider": "Smtp", "Email__PasswordResetTransport": "Ses",
            "Email__ActivationTransport": "Smtp", "Email__Transport": "Smtp",
            "Email__PasswordResetSesRegion": "us-east-2"})
        self.assertEqual(container["secrets"], self.task["containerDefinitions"][0]["secrets"])

    def test_rollback_removes_only_dedicated_role_and_region(self):
        self.task = json.loads(self.run_filter("Ses").stdout)
        result = json.loads(self.run_filter("Smtp").stdout)
        self.assertNotIn("taskRoleArn", result)
        self.assertNotIn("Email__PasswordResetSesRegion", str(result))
        self.assertIn('"value": "Smtp"', json.dumps(result))
        self.task["taskRoleArn"] = "arn:aws:iam::123456789012:role/existing"
        self.assertEqual(json.loads(self.run_filter("Smtp").stdout)["taskRoleArn"], self.task["taskRoleArn"])
        self.assertNotEqual(self.run_filter("Ses", check=False).returncode, 0)

    def test_rejects_invalid_settings_and_non_auth_tasks(self):
        self.assertNotEqual(self.run_filter("invalid", check=False).returncode, 0)
        self.task["containerDefinitions"][0]["secrets"].append({"name": "Email__PasswordResetTransport"})
        self.assertNotEqual(self.run_filter("Ses", check=False).returncode, 0)
        self.assertNotEqual(self.run_filter("Smtp", check=False).returncode, 0)
        self.task["family"] = "agenticwellness-api"
        self.assertNotEqual(self.run_filter("Ses", check=False).returncode, 0)

    def test_activation_ses_uses_the_same_role_independently_of_reset(self):
        rendered = json.loads(self.run_filter("Smtp", activation="Ses").stdout)
        environment = {item["name"]: item["value"] for item in rendered["containerDefinitions"][0]["environment"]}
        self.assertEqual(rendered["taskRoleArn"], ROLE)
        self.assertEqual(environment["Email__PasswordResetTransport"], "Smtp")
        self.assertEqual(environment["Email__ActivationTransport"], "Ses")
        self.assertEqual(environment["Email__PasswordResetSesRegion"], "us-east-2")

    def test_role_stays_until_both_transports_return_to_smtp(self):
        self.task = json.loads(self.run_filter("Ses", activation="Ses").stdout)
        only_reset = json.loads(self.run_filter("Ses", activation="Smtp").stdout)
        self.assertEqual(only_reset["taskRoleArn"], ROLE)
        self.task = json.loads(self.run_filter("Smtp", activation="Ses").stdout)
        rolled_back = json.loads(self.run_filter("Smtp", activation="Smtp").stdout)
        self.assertNotIn("taskRoleArn", rolled_back)
        self.assertNotIn("Email__PasswordResetSesRegion", json.dumps(rolled_back))

    def test_rejects_invalid_activation_transport_and_secret(self):
        self.assertNotEqual(self.run_filter("Smtp", check=False, activation="invalid").returncode, 0)
        self.task["containerDefinitions"][0]["secrets"].append({"name": "Email__ActivationTransport"})
        self.assertNotEqual(self.run_filter("Smtp", check=False, activation="Ses").returncode, 0)
        self.task["containerDefinitions"][0]["secrets"].pop()
        self.task["taskRoleArn"] = "arn:aws:iam::123456789012:role/existing"
        self.assertNotEqual(self.run_filter("Smtp", check=False, activation="Ses").returncode, 0)

    def test_general_ses_sets_role_and_keeps_it_until_every_transport_is_smtp(self):
        rendered = json.loads(self.run_filter("Smtp", general="Ses").stdout)
        environment = {item["name"]: item["value"] for item in rendered["containerDefinitions"][0]["environment"]}
        self.assertEqual(rendered["taskRoleArn"], ROLE)
        self.assertEqual(environment["Email__Transport"], "Ses")
        self.assertEqual(environment["Email__PasswordResetSesRegion"], "us-east-2")
        self.task = rendered
        kept = json.loads(self.run_filter("Smtp", activation="Smtp", general="Ses").stdout)
        self.assertEqual(kept["taskRoleArn"], ROLE)
        rolled_back = json.loads(self.run_filter("Smtp", activation="Smtp", general="Smtp").stdout)
        self.assertNotIn("taskRoleArn", rolled_back)

    def test_rejects_invalid_general_transport_and_secret(self):
        self.assertNotEqual(self.run_filter("Smtp", check=False, general="invalid").returncode, 0)
        self.task["containerDefinitions"][0]["secrets"].append({"name": "Email__Transport"})
        self.assertNotEqual(self.run_filter("Smtp", check=False, general="Ses").returncode, 0)
