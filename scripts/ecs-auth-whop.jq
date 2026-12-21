# Configura la pasarela Whop en la task definition de Auth (stack agenticwellness).
# Entradas (--arg): enabled, environment, allowSandbox, account, monthly, annual, secret.
# - Sin `secret`: no toca nada, salvo que la task ya tenga Whop (retirarlo en silencio
#   dejaría sin conciliar suscripciones vivas). Para dejar de vender: enabled=false.
# - Con `secret`: valida identificadores y ARN y deja exactamente una entrada por nombre.
# Nunca recibe valores secretos: solo la referencia de Secrets Manager.
def upsert($items):
  ($items | map(.name)) as $names |
  [.[]? | select(.name as $n | $names | index($n) | not)] + $items;

([.containerDefinitions[] | select(.name == "auth")]) as $auth |
if ($auth | length) != 1 then
  error("expected one auth container")
elif $secret == "" then
  if ([$auth[0].environment[]?, $auth[0].secrets[]? | select(.name | startswith("Whop__"))] | length) > 0 then
    error("WHOP_SECRET_ARN is empty but the task already uses Whop; set WHOP_ENABLED=false to stop new sales instead")
  else . end
elif ($enabled | IN("true", "false") | not) then
  error("WHOP_ENABLED must be true or false")
elif ($environment | IN("sandbox", "production") | not) then
  error("WHOP_ENVIRONMENT must be sandbox or production")
elif $environment == "sandbox" and $allowSandbox != "true" then
  error("WHOP_ENVIRONMENT=sandbox in production requires WHOP_ALLOW_SANDBOX_IN_PRODUCTION=true")
elif ($account | test("^biz_[A-Za-z0-9]+$") | not) then
  error("WHOP_ACCOUNT_ID must be a biz_ identifier")
elif ([$monthly, $annual] | all(test("^plan_[A-Za-z0-9]+$")) | not) or $monthly == $annual then
  error("WHOP_MONTHLY_VARIANT_ID and WHOP_ANNUAL_VARIANT_ID must be two different plan_ identifiers")
elif ($secret | test("^arn:aws:secretsmanager:us-east-2:[0-9]{12}:secret:cooppadresd/auth-whop(-[A-Za-z0-9]+)+$") | not) then
  error("WHOP_SECRET_ARN must be the full ARN of a cooppadresd/auth-whop* secret")
else
  (.containerDefinitions[] | select(.name == "auth")) |= (
    .environment = ((.environment // []) | upsert([
      {name: "Whop__Enabled", value: $enabled},
      {name: "Whop__Environment", value: $environment},
      {name: "Whop__AllowSandboxInProduction", value: (if $environment == "sandbox" then "true" else "false" end)},
      {name: "Whop__AccountId", value: $account},
      {name: "Whop__MonthlyVariantId", value: $monthly},
      {name: "Whop__AnnualVariantId", value: $annual}
    ]) | map(select(.name | IN("Whop__ApiKey", "Whop__WebhookSecret") | not))) |
    .secrets = ((.secrets // []) | upsert([
      {name: "Whop__ApiKey", valueFrom: "\($secret):api_key::"},
      {name: "Whop__WebhookSecret", valueFrom: "\($secret):webhook_secret::"}
    ]))
  )
end
