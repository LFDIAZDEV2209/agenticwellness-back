def recovery_keys: ["Email__PasswordResetTransport", "Email__ActivationTransport", "Email__Transport", "Email__PasswordResetSesRegion"];
def recovery_role: "arn:aws:iam::933629770820:role/cooppadresd-auth-password-reset-ses";
($ARGS.named.activation // "Smtp") as $activation
| ($ARGS.named.general // "Smtp") as $general
| ($transport == "Ses" or $activation == "Ses" or $general == "Ses") as $ses

| if .family != "agenticwellness-auth" or .containerDefinitions[0].name != "auth" then
  error("Expected the Agentic Wellness Auth task")
elif $transport != "Smtp" and $transport != "Ses" then
  error("AUTH_PASSWORD_RESET_TRANSPORT_DEV must be Smtp or Ses")
elif $activation != "Smtp" and $activation != "Ses" then
  error("AUTH_ACTIVATION_TRANSPORT_DEV must be Smtp or Ses")
elif $general != "Smtp" and $general != "Ses" then
  error("AUTH_EMAIL_TRANSPORT_DEV must be Smtp or Ses")
elif any(.containerDefinitions[0].secrets[]?; .name as $key | recovery_keys | index($key) != null) then
  error("Email transport settings must not be configured as secrets")
elif $ses and .taskRoleArn != null and .taskRoleArn != recovery_role then
  error("Refusing to replace a different Auth task role")
else
  .containerDefinitions[0].environment |= (
    (. // []) | map(select(.name as $key | recovery_keys | index($key) == null)) +
    [{name: "Email__PasswordResetTransport", value: $transport}] +
    [{name: "Email__ActivationTransport", value: $activation}] +
    [{name: "Email__Transport", value: $general}] +
    (if $ses then [{name: "Email__PasswordResetSesRegion", value: "us-east-2"}] else [] end)
  )
  | if $ses then .taskRoleArn = recovery_role
    elif .taskRoleArn == recovery_role then del(.taskRoleArn)
    else . end
end
