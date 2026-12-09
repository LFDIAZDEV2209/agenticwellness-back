-- AWA-110: conteo agregado y de solo lectura. No imprime filas individuales.
-- Ejecutar con psql -X -v ON_ERROR_STOP=1 -f scripts/qa/awa-110-email-count-readonly.sql.
BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '30s';
SET LOCAL lock_timeout = '3s';
-- No elude RLS: aborta si una política limitaría la visibilidad del rol.
SET LOCAL row_security = off;
WITH app AS (
    SELECT "Id" FROM auth."Applications" WHERE "Code" = 'app'
), members AS (
    SELECT DISTINCT u."Id" AS user_id,
           NULLIF(btrim(u."Email",
               U&'\0009\000A\000B\000C\000D\0020\0085\00A0\1680'
                   || U&'\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200A\2028\2029\202F\205F\3000'
           ), '') AS email,
           u."EmailConfirmed" AS confirmed,
           u."PasswordHash" IS NOT NULL AS has_password
    FROM auth."Users" u
    JOIN auth."UserApplications" ua ON ua."UserId" = u."Id" AND NOT ua."IsSuspended"
    JOIN app ON app."Id" = ua."ApplicationId"
    WHERE u."IsActive" AND u."DeletionRequestedAt" IS NULL AND u."PurgedAt" IS NULL
), m AS (
    SELECT members.*, EXISTS (
        SELECT 1 FROM app.patient_profiles p WHERE p.user_id = members.user_id AND p.status = 'Inactivo'
    ) AS blocked
    FROM members
)
SELECT 'total_activos' AS metrica, count(*) AS n FROM m
UNION ALL SELECT 'bloqueados_inactivo', count(*) FILTER (WHERE blocked) FROM m
UNION ALL SELECT 'sin_email', count(*) FILTER (WHERE email IS NULL AND NOT blocked) FROM m
UNION ALL SELECT 'email_confirmado', count(*) FILTER (WHERE email IS NOT NULL AND confirmed AND NOT blocked) FROM m
UNION ALL SELECT 'sin_clave_email_sin_confirmar_(elegible_reset)', count(*) FILTER (WHERE email IS NOT NULL AND NOT confirmed AND NOT has_password AND NOT blocked) FROM m
UNION ALL SELECT 'con_clave_email_sin_confirmar_(sin_reset)', count(*) FILTER (WHERE email IS NOT NULL AND NOT confirmed AND has_password AND NOT blocked) FROM m
UNION ALL SELECT 'sin_clave_total', count(*) FILTER (WHERE NOT has_password AND NOT blocked) FROM m;
SELECT c.relrowsecurity AS rls_patient_profiles, r.rolbypassrls AS rol_bypass_rls
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace, pg_roles r
WHERE n.nspname = 'app' AND c.relname = 'patient_profiles' AND r.rolname = current_user;
ROLLBACK;
