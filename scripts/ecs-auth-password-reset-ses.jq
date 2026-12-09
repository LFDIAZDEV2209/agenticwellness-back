def recovery_keys: ["Email__PasswordResetTransport", "Email__PasswordResetSesRegion"];
def recovery_role: "arn:aws:iam::933629770820:role/cooppadresd-auth-password-reset-ses";

if .family != "agenticwellness-auth" or .containerDefinitions[0].name != "auth" then
  error("Expected the Agentic Wellness Auth task")
elif $transport != "Smtp" and $transport != "Ses" then
  error("AUTH_PASSWORD_RESET_TRANSPORT_DEV must be Smtp or Ses")
elif any(.containerDefinitions[0].secrets[]?; .name as $key | recovery_keys | index($key) != null) then
  error("Password reset transport settings must not be configured as secrets")
elif $transport == "Ses" and .taskRoleArn != null and .taskRoleArn != recovery_role then
  error("Refusing to replace a different Auth task role")
else
  .containerDefinitions[0].environment |= (
    (. // []) | map(select(.name as $key | recovery_keys | index($key) == null)) +
    [{name: "Email__PasswordResetTransport", value: $transport}] +
    (if $transport == "Ses" then [{name: "Email__PasswordResetSesRegion", value: "us-east-2"}] else [] end)
  )
  | if $transport == "Ses" then .taskRoleArn = recovery_role
    elif .taskRoleArn == recovery_role then del(.taskRoleArn)
    else . end
end
