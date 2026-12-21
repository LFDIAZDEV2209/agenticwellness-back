"""El despliegue de Auth configura Whop solo con referencias válidas y nunca lo retira en silencio."""

import copy
import json
from pathlib import Path
import subprocess
import unittest


ROOT = Path(__file__).resolve().parents[2]
ARN = "arn:aws:secretsmanager:us-east-2:123456789012:secret:cooppadresd/auth-whop-AbC123"
VALID = {
    "enabled": "true",
    "allowSandbox": "false",
    "environment": "production",
    "account": "biz_abc",
    "monthly": "plan_month",
    "annual": "plan_year",
    "secret": ARN,
}


def task():
    return {
        "family": "agenticwellness-auth",
        "containerDefinitions": [
            {
                "name": "auth",
                "environment": [{"name": "feature", "value": "on"}],
                "secrets": [{"name": "Email__Password", "valueFrom": "arn:smtp"}],
            },
            {"name": "sidecar", "environment": []},
        ],
    }


def apply(definition, **overrides):
    args = {**VALID, **overrides}
    command = ["jq", "-ce"]
    for key, value in args.items():
        command += ["--arg", key, value]
    command += ["-f", str(ROOT / "scripts/ecs-auth-whop.jq")]
    return subprocess.run(
        command, input=json.dumps(definition), capture_output=True, text=True
    )


def env(result):
    container = json.loads(result.stdout)["containerDefinitions"][0]
    return (
        {e["name"]: e["value"] for e in container["environment"]},
        {s["name"]: s["valueFrom"] for s in container["secrets"]},
    )


class AuthWhopTests(unittest.TestCase):
    def test_configures_references_and_keeps_other_settings(self):
        result = apply(task())
        self.assertEqual(result.returncode, 0, result.stderr)
        values, secrets = env(result)
        self.assertEqual(values["feature"], "on")
        self.assertEqual(values["Whop__Environment"], "production")
        self.assertEqual(values["Whop__AnnualVariantId"], "plan_year")
        self.assertEqual(secrets["Whop__ApiKey"], f"{ARN}:api_key::")
        self.assertEqual(secrets["Whop__WebhookSecret"], f"{ARN}:webhook_secret::")
        self.assertEqual(secrets["Email__Password"], "arn:smtp")
        self.assertEqual(
            json.loads(result.stdout)["containerDefinitions"][1],
            task()["containerDefinitions"][1],
        )

    def test_is_idempotent_and_kill_switch_only_changes_enabled(self):
        first = json.loads(apply(task()).stdout)
        again = apply(first)
        self.assertEqual(json.loads(again.stdout), first)
        stopped = apply(first, enabled="false")
        expected = copy.deepcopy(first)
        for item in expected["containerDefinitions"][0]["environment"]:
            if item["name"] == "Whop__Enabled":
                item["value"] = "false"
        self.assertEqual(json.loads(stopped.stdout), expected)

    def test_secret_values_never_travel_as_plain_env(self):
        definition = task()
        definition["containerDefinitions"][0]["environment"].append(
            {"name": "Whop__ApiKey", "value": "leaked"}
        )
        values, _ = env(apply(definition))
        self.assertNotIn("Whop__ApiKey", values)

    def test_without_secret_is_noop_but_refuses_to_drop_live_integration(self):
        untouched = apply(task(), secret="")
        self.assertEqual(json.loads(untouched.stdout), task())
        configured = json.loads(apply(task()).stdout)
        self.assertNotEqual(apply(configured, secret="").returncode, 0)

    def test_sandbox_needs_explicit_authorization(self):
        self.assertNotEqual(apply(task(), environment="sandbox").returncode, 0)
        values, _ = env(apply(task(), environment="sandbox", allowSandbox="true"))
        self.assertEqual(values["Whop__AllowSandboxInProduction"], "true")
        values, _ = env(apply(task(), allowSandbox="true"))
        self.assertEqual(values["Whop__AllowSandboxInProduction"], "false")

    def test_rejects_invalid_values(self):
        for overrides in (
            {"enabled": "yes"},
            {"environment": "live"},
            {"account": "acct_1"},
            {"monthly": "plan_year"},
            {"annual": "prod_1"},
            {
                "secret": "arn:aws:secretsmanager:us-east-2:123456789012:secret:cooppadresd/whop-AbC123"
            },
        ):
            with self.subTest(overrides=overrides):
                self.assertNotEqual(apply(task(), **overrides).returncode, 0)


if __name__ == "__main__":
    unittest.main()
