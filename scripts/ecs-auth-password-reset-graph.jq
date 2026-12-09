def guid: test("^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$") and . != "00000000-0000-0000-0000-000000000000";
def owned: .name == "Email__PasswordResetProvider" or (.name | startswith("Email__PasswordResetGraph__"));

if $enabled != "true" and $enabled != "false" then
  error("AUTH_RESET_GRAPH_ENABLED must be true or false")
elif $enabled == "true" and (
  ([$tenant, $client, $sender] | all(guid) | not) or
  ($secret | test("^arn:aws:secretsmanager:us-east-2:933629770820:secret:cooppadresd/auth-reset-graph-[A-Za-z0-9]{6}$") | not)
) then
  error("The three Graph IDs and dedicated Ohio Secrets Manager ARN are required")
else
  .containerDefinitions[0] |= (
    .environment = [(.environment // [])[] | select(owned | not)] |
    .secrets = [(.secrets // [])[] | select(owned | not)] |
    if $enabled == "true" then
      .environment += [
        {name:"Email__PasswordResetProvider", value:"MicrosoftGraph"},
        {name:"Email__PasswordResetGraph__TenantId", value:$tenant},
        {name:"Email__PasswordResetGraph__ClientId", value:$client},
        {name:"Email__PasswordResetGraph__SenderObjectId", value:$sender}
      ] |
      .secrets += [{name:"Email__PasswordResetGraph__ClientSecret",valueFrom:$secret}]
    else . end
  )
end
