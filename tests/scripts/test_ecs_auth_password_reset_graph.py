import json
import os
from pathlib import Path
import subprocess
import unittest


SCRIPT = Path(__file__).resolve().parents[2] / 'scripts' / 'ecs-auth-password-reset-graph.jq'
TENANT = '11111111-1111-4111-8111-111111111111'
CLIENT = '22222222-2222-4222-8222-222222222222'
SENDER = '33333333-3333-4333-8333-333333333333'
SECRET = 'arn:aws:secretsmanager:us-east-2:933629770820:secret:cooppadresd/auth-reset-graph-Xx1234'


class AuthPasswordResetGraphTaskDefinitionTest(unittest.TestCase):
    def render(self, enabled, tenant=TENANT, secret=SECRET):
        original = {"containerDefinitions": [{
            "environment": [{"name": "Email__Provider", "value": "Smtp"},
                            {"name": "Email__PasswordResetGraph__TenantId", "value": "stale"}],
            "secrets": [{"name": "Email__SmtpPassword", "valueFrom": "untouched"},
                        {"name": "Email__PasswordResetGraph__ClientSecret", "valueFrom": "stale"}],
        }]}
        return subprocess.run(
            [os.environ.get('AWA110_JQ', 'jq'), '-ce', '--arg', 'enabled', enabled,
             '--arg', 'tenant', tenant, '--arg', 'client', CLIENT, '--arg', 'sender', SENDER,
             '--arg', 'secret', secret, '-f', str(SCRIPT)],
            input=json.dumps(original), capture_output=True, text=True, timeout=15,
        )

    def test_disabled_removes_stale_graph_fields_without_touching_smtp(self):
        result = self.render('false', tenant='', secret='')
        self.assertEqual(0, result.returncode, result.stderr)
        actual = json.loads(result.stdout)['containerDefinitions'][0]
        self.assertEqual([{"name": "Email__Provider", "value": "Smtp"}], actual['environment'])
        self.assertEqual([{"name": "Email__SmtpPassword", "valueFrom": "untouched"}], actual['secrets'])

    def test_uses_dedicated_secret_reference_and_keeps_smtp(self):
        result = self.render('true')
        self.assertEqual(0, result.returncode, result.stderr)
        actual = json.loads(result.stdout)['containerDefinitions'][0]
        env = {item['name']: item['value'] for item in actual['environment']}
        self.assertEqual('Smtp', env['Email__Provider'])
        self.assertEqual('MicrosoftGraph', env['Email__PasswordResetProvider'])
        self.assertEqual(TENANT, env['Email__PasswordResetGraph__TenantId'])
        self.assertEqual(CLIENT, env['Email__PasswordResetGraph__ClientId'])
        self.assertEqual(SENDER, env['Email__PasswordResetGraph__SenderObjectId'])
        self.assertNotIn('Email__PasswordResetGraph__ClientSecret', env)
        self.assertEqual(SECRET, {x['name']: x['valueFrom'] for x in actual['secrets']}['Email__PasswordResetGraph__ClientSecret'])

    def test_malformed_values_fail_before_registering_a_task(self):
        for values in ({'enabled': 'maybe'}, {'enabled': 'true', 'tenant': 'not-an-id'},
                       {'enabled': 'true', 'secret': 'a-plaintext-value'}):
            with self.subTest(values=values):
                result = self.render(**values)
                self.assertNotEqual(0, result.returncode)
                self.assertFalse(result.stdout)


if __name__ == '__main__':
    unittest.main()
