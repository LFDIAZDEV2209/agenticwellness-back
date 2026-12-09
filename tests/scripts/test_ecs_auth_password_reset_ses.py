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

    def run_filter(self, transport, check=True):
        return subprocess.run(
            ["jq", "-ce", "--arg", "transport", transport, "-f", str(SCRIPT)],
            input=json.dumps(self.task), text=True, capture_output=True, check=check,
        )

    def test_ses_sets_dedicated_role_without_changing_general_mail(self):
        rendered = json.loads(self.run_filter("Ses").stdout)
        container = rendered["containerDefinitions"][0]
        environment = {item["name"]: item["value"] for item in container["environment"]}
        self.assertEqual(rendered["taskRoleArn"], ROLE)
        self.assertEqual(environment, {"Email__Provider": "Smtp", "Email__PasswordResetTransport": "Ses",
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
