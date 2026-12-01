using CoppAddresd.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CoppAddresd.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261130190000_EnableHealthTenantIsolation")]
public sealed class EnableHealthTenantIsolation : Migration
{
    // Los hijos consultan su padre con RLS, usando la PK existente.
    private static readonly (string Table, string Column, string Parent, string ParentKey)[] HealthRows =
    [
        ("person", "patient_id", "patient_profiles", "id"),
        ("consent", "person_id", "person", "patient_id"),
        ("screening", "person_id", "person", "patient_id"),
        ("daily_log", "person_id", "person", "patient_id"),
        ("engine_event", "person_id", "person", "patient_id"),
        ("plan_snapshot", "person_id", "person", "patient_id"),
        ("professional_review", "person_id", "person", "patient_id"),
        ("engine_pause_day", "person_id", "person", "patient_id"),
        ("ai_plan_decision", "person_id", "person", "patient_id"),
        ("audit_log", "person_id", "person", "patient_id"),
        ("patient_diagnoses", "patient_id", "patient_profiles", "id"),
        ("patient_medications", "patient_id", "patient_profiles", "id"),
        ("patient_allergies", "patient_id", "patient_profiles", "id"),
        ("vital_signs_legacy", "patient_id", "patient_profiles", "id"),
        ("encounters", "patient_id", "patient_profiles", "id"),
        ("clinical_measurements", "patient_id", "patient_profiles", "id"),
        ("patient_professionals", "patient_id", "patient_profiles", "id"),
        ("program_enrollments", "patient_id", "patient_profiles", "id"),
        ("nutrition_cycles", "patient_id", "patient_profiles", "id"),
        ("nutrition_prescriptions", "patient_id", "patient_profiles", "id"),
        ("nutrition_intake_logs", "patient_id", "patient_profiles", "id"),
        ("health_test_assignments", "patient_id", "patient_profiles", "id"),
        ("health_test_evaluations", "patient_id", "patient_profiles", "id"),
        ("documents", "patient_id", "patient_profiles", "id"),
        ("nutrition_plans", "patient_id", "patient_profiles", "id"),
        ("nutrition_plan_assignments", "patient_id", "patient_profiles", "id"),
        ("nutrition_draft_reservations", "patient_id", "patient_profiles", "id"),
        ("nutrition_intake_day_reviews", "patient_id", "patient_profiles", "id"),
        ("nutrition_intake_requests", "patient_id", "patient_profiles", "id"),
        ("health_test_battery_assignments", "patient_id", "patient_profiles", "id"),
        ("health_test_alerts", "patient_id", "patient_profiles", "id"),
        ("health_test_comments", "patient_id", "patient_profiles", "id"),
        ("health_test_notifications", "patient_id", "patient_profiles", "id"),
        ("health_test_responses", "evaluation_id", "health_test_evaluations", "id"),
        ("health_test_results", "evaluation_id", "health_test_evaluations", "id"),
        ("program_weeks", "enrollment_id", "program_enrollments", "id"),
        ("nutrition_plan_days", "plan_id", "nutrition_plans", "id"),
        ("nutrition_plan_review_events", "plan_id", "nutrition_plans", "id"),
        ("nutrition_cycle_highlights", "cycle_id", "nutrition_cycles", "id"),
        ("nutrition_cycle_reviews", "cycle_id", "nutrition_cycles", "id"),
        ("nutrition_cycle_attachments", "review_id", "nutrition_cycle_reviews", "id"),
        ("nutrition_prescription_events", "prescription_id", "nutrition_prescriptions", "id"),
        ("nutrition_prescription_meals", "prescription_id", "nutrition_prescriptions", "id"),
        ("nutrition_prescription_items", "meal_id", "nutrition_prescription_meals", "id"),
    ];

    private const string MotorTables = """
        app.person, app.consent, app.screening, app.daily_log, app.engine_event, app.plan_snapshot,
        app.professional_review, app.engine_pause_day, app.ai_plan_decision, app.audit_log,
        app.engine_params, erp.motor365_parameter_drafts
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE INDEX CONCURRENTLY IF NOT EXISTS ix_activity_logs_tenant_time
                ON audit.activity_logs ((metadata ->> 'tenant_id'), occurred_at DESC, id DESC)
                WHERE metadata ->> 'tenant_id' IS NOT NULL;
            """, suppressTransaction: true);

        migrationBuilder.Sql("""
            CREATE FUNCTION app.health_scope() RETURNS text
            LANGUAGE sql STABLE SET search_path = pg_catalog AS $$
                SELECT nullif(current_setting('copp.health_mode', true), '')
            $$;

            CREATE FUNCTION app.health_system() RETURNS boolean
            LANGUAGE sql STABLE SET search_path = pg_catalog AS $$
                SELECT app.health_scope() = 'system' OR
                    (app.health_scope() IS NULL AND current_user =
                        (SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'app.patient_profiles'::regclass))
            $$;

            CREATE FUNCTION app.health_org(clinic uuid) RETURNS uuid
            LANGUAGE sql STABLE SET search_path = pg_catalog AS $$
                SELECT organization_id FROM erp.clinics WHERE id = clinic
            $$;

            CREATE FUNCTION app.health_can_write() RETURNS boolean
            LANGUAGE sql STABLE SET search_path = pg_catalog AS $$
                SELECT current_setting('copp.health_read_only', true) IS DISTINCT FROM 'true'
            $$;

            CREATE FUNCTION app.health_visible(clinic uuid, patient_user uuid) RETURNS boolean
            LANGUAGE sql STABLE SET search_path = pg_catalog AS $$
                SELECT CASE app.health_scope()
                    WHEN 'global' THEN true
                    WHEN 'self' THEN patient_user = nullif(current_setting('copp.health_user_id', true), '')::uuid
                    WHEN 'tenant' THEN
                        app.health_org(clinic) = nullif(current_setting('copp.health_org_id', true), '')::uuid
                        AND (nullif(current_setting('copp.health_clinic_id', true), '') IS NULL
                             OR clinic = nullif(current_setting('copp.health_clinic_id', true), '')::uuid)
                    ELSE app.health_system()
                END
            $$;

            CREATE FUNCTION audit.record_health_access(resource text, resource_id text, clinic uuid)
            RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
            BEGIN
                IF app.health_scope() IS DISTINCT FROM 'deny'
                    AND nullif(current_setting('audit.user_id', true), '') IS NOT NULL THEN
                    INSERT INTO audit.activity_logs (action, schema_name, table_name, record_id,
                        actor_type, user_id, user_email, user_role, ip_address, request_id, correlation_id, metadata)
                    VALUES ('Access', 'app', left(resource, 64), resource_id,
                        'USER', nullif(current_setting('audit.user_id', true), '')::uuid,
                        nullif(current_setting('audit.user_email', true), ''),
                        nullif(current_setting('audit.user_role', true), ''),
                        nullif(current_setting('audit.ip_address', true), ''),
                        nullif(current_setting('audit.request_id', true), ''),
                        nullif(current_setting('audit.correlation_id', true), ''),
                        jsonb_strip_nulls(jsonb_build_object('tenant_id',
                            coalesce(app.health_org(clinic), nullif(current_setting('copp.health_org_id', true), '')::uuid),
                            'clinic_id', coalesce(clinic, nullif(current_setting('copp.health_clinic_id', true), '')::uuid))));
                END IF;
            END
            $$;

            CREATE FUNCTION audit.health_change() RETURNS trigger
            LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
            DECLARE
                resource jsonb := CASE WHEN TG_OP = 'DELETE' THEN to_jsonb(OLD) ELSE to_jsonb(NEW) END;
                clinic uuid;
                previous_clinic uuid;
                patient uuid;
                resource_id text;
            BEGIN
                IF TG_TABLE_NAME = 'patient_profiles' THEN
                    clinic := (resource ->> 'clinic_id')::uuid;
                    IF TG_OP = 'UPDATE' THEN previous_clinic := OLD.clinic_id; END IF;
                ELSIF TG_ARGV[1] <> '' THEN
                    patient := (resource ->> TG_ARGV[1])::uuid;
                    IF TG_ARGV[2] <> '' THEN
                        EXECUTE TG_ARGV[2] INTO patient USING patient;
                    END IF;
                    SELECT p.clinic_id INTO clinic FROM app.patient_profiles p WHERE p.id = patient;
                END IF;
                clinic := coalesce(clinic, nullif(resource ->> 'clinic_id', '')::uuid);
                SELECT string_agg(resource ->> key, ':' ORDER BY position) INTO resource_id
                  FROM unnest(string_to_array(TG_ARGV[0], ',')) WITH ORDINALITY AS keys(key, position);

                INSERT INTO audit.activity_logs (action, schema_name, table_name, record_id,
                    actor_type, user_id, user_email, user_role, ip_address, request_id, correlation_id, metadata)
                VALUES (TG_OP, TG_TABLE_SCHEMA, TG_TABLE_NAME, resource_id,
                    coalesce(nullif(current_setting('audit.actor_type', true), ''),
                        CASE WHEN nullif(current_setting('copp.health_user_id', true), '') IS NULL THEN 'SYSTEM' ELSE 'USER' END),
                    coalesce(nullif(current_setting('audit.user_id', true), ''), nullif(current_setting('copp.health_user_id', true), ''))::uuid,
                    nullif(current_setting('audit.user_email', true), ''), nullif(current_setting('audit.user_role', true), ''),
                    nullif(current_setting('audit.ip_address', true), ''), nullif(current_setting('audit.request_id', true), ''),
                    nullif(current_setting('audit.correlation_id', true), ''),
                    jsonb_strip_nulls(jsonb_build_object('tenant_id',
                        coalesce(app.health_org(clinic), nullif(current_setting('copp.health_org_id', true), '')::uuid),
                        'clinic_id', coalesce(clinic, nullif(current_setting('copp.health_clinic_id', true), '')::uuid),
                        'previous_tenant_id', app.health_org(previous_clinic))));
                RETURN NULL;
            END
            $$;

            REVOKE ALL ON FUNCTION audit.record_health_access(text, text, uuid) FROM PUBLIC;
            REVOKE ALL ON FUNCTION audit.health_change() FROM PUBLIC;
            GRANT EXECUTE ON FUNCTION audit.record_health_access(text, text, uuid) TO app_user;
            """);
        migrationBuilder.Sql("""
            ALTER TABLE audit.activity_logs ENABLE ROW LEVEL SECURITY;
            ALTER TABLE audit.activity_logs FORCE ROW LEVEL SECURITY;
            CREATE POLICY health_audit_read ON audit.activity_logs FOR SELECT USING (
                app.health_system() OR app.health_scope() = 'global' OR
                (app.health_scope() = 'tenant'
                 AND metadata ->> 'tenant_id' = current_setting('copp.health_org_id', true)
                 AND (nullif(current_setting('copp.health_clinic_id', true), '') IS NULL
                      OR metadata ->> 'clinic_id' = current_setting('copp.health_clinic_id', true)))
            );
            CREATE POLICY health_audit_append ON audit.activity_logs FOR INSERT WITH CHECK (
                current_user = (SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'audit.activity_logs'::regclass)
                OR app.health_can_write()
            );
            CREATE POLICY health_audit_delete ON audit.activity_logs FOR DELETE USING (app.health_system());
            CREATE POLICY health_audit_update ON audit.activity_logs FOR UPDATE
                USING (app.health_system()) WITH CHECK (app.health_system());
            """);

        migrationBuilder.Sql($"""
            GRANT SELECT, INSERT, UPDATE, DELETE ON {MotorTables} TO app_user;
            GRANT SELECT ON app.vital_signs_legacy, app.measurement_metrics, app.clinical_measurements TO app_user;
            ALTER VIEW app.vital_signs SET (security_invoker = true);
            """);
        Protect(migrationBuilder, "app.patient_profiles", "app.health_visible(clinic_id, user_id)");
        Audit(migrationBuilder, "app.patient_profiles", "");
        foreach (var (table, column, parent, parentKey) in HealthRows)
        {
            var visibility = $"app.health_system() OR EXISTS (SELECT 1 FROM app.{parent} p WHERE p.{parentKey} = {table}.{column})";
            if (table == "nutrition_plans")
                visibility += " OR (is_template AND patient_id IS NULL)";
            if (table == "documents")
                visibility += " OR (patient_id IS NULL AND (clinic_id IS NULL OR app.health_visible(clinic_id, NULL)))";
            Protect(migrationBuilder, $"app.{table}", visibility, table == "audit_log"
                ? "app.health_can_write() OR action LIKE '%.read'" : "app.health_can_write()");
            Audit(migrationBuilder, $"app.{table}", column, PatientLookup(parent, parentKey));
        }

        Protect(migrationBuilder, "app.engine_params", "true");
        Protect(migrationBuilder, "erp.motor365_parameter_drafts", "true");
        Audit(migrationBuilder, "app.engine_params", "");
        Audit(migrationBuilder, "erp.motor365_parameter_drafts", "");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var table in HealthRows.Select(x => $"app.{x.Table}").Concat(["app.patient_profiles", "app.engine_params", "erp.motor365_parameter_drafts"]))
        {
            migrationBuilder.Sql($"""
                DROP TRIGGER kan155_health_changes ON {table};
                DROP POLICY health_visible ON {table};
                DROP POLICY health_insert ON {table};
                DROP POLICY health_update ON {table};
                DROP POLICY health_delete ON {table};
                ALTER TABLE {table} NO FORCE ROW LEVEL SECURITY;
                ALTER TABLE {table} DISABLE ROW LEVEL SECURITY;
                """);
        }

        migrationBuilder.Sql($"""
            ALTER VIEW app.vital_signs RESET (security_invoker);
            REVOKE SELECT ON app.vital_signs_legacy, app.measurement_metrics, app.clinical_measurements FROM app_user;
            REVOKE SELECT, INSERT, UPDATE, DELETE ON {MotorTables} FROM app_user;
            """);
        migrationBuilder.Sql("""
            DROP INDEX audit.ix_activity_logs_tenant_time;
            DROP POLICY health_audit_read ON audit.activity_logs;
            DROP POLICY health_audit_append ON audit.activity_logs;
            DROP POLICY health_audit_delete ON audit.activity_logs;
            DROP POLICY health_audit_update ON audit.activity_logs;
            ALTER TABLE audit.activity_logs NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE audit.activity_logs DISABLE ROW LEVEL SECURITY;
            DROP FUNCTION audit.health_change();
            DROP FUNCTION audit.record_health_access(text, text, uuid);
            DROP FUNCTION app.health_visible(uuid, uuid);
            DROP FUNCTION app.health_can_write();
            DROP FUNCTION app.health_org(uuid);
            DROP FUNCTION app.health_system();
            DROP FUNCTION app.health_scope();
            """);
    }

    private static void Protect(MigrationBuilder migrationBuilder, string table, string visibility,
        string insert = "app.health_can_write()") =>
        migrationBuilder.Sql($"""
            ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {table} FORCE ROW LEVEL SECURITY;
            CREATE POLICY health_visible ON {table} USING ({visibility}) WITH CHECK ({visibility});
            CREATE POLICY health_insert ON {table} AS RESTRICTIVE FOR INSERT WITH CHECK ({insert});
            CREATE POLICY health_update ON {table} AS RESTRICTIVE FOR UPDATE
                USING (app.health_can_write()) WITH CHECK (app.health_can_write());
            CREATE POLICY health_delete ON {table} AS RESTRICTIVE FOR DELETE USING (app.health_can_write());
            """);

    private static string PatientLookup(string parent, string key)
    {
        var lookup = "$1";
        while (parent != "patient_profiles")
        {
            var ancestor = HealthRows.Single(row => row.Table == parent);
            if (ancestor.Column != key)
                lookup = $"(SELECT {ancestor.Column} FROM app.{parent} WHERE {key} = {lookup})";
            (parent, key) = (ancestor.Parent, ancestor.ParentKey);
        }
        return lookup == "$1" ? "" : $"SELECT {lookup}";
    }

    private static void Audit(MigrationBuilder migrationBuilder, string table, string patient,
        string patientLookup = "") =>
        migrationBuilder.Sql($"""
            DO $attach$
            DECLARE keys text;
            BEGIN
                SELECT string_agg(a.attname, ',' ORDER BY k.position) INTO keys
                FROM pg_catalog.pg_index i
                CROSS JOIN LATERAL unnest(i.indkey::smallint[]) WITH ORDINALITY AS k(attnum, position)
                JOIN pg_catalog.pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum
                WHERE i.indrelid = '{table}'::regclass AND i.indisprimary;
                IF keys IS NULL THEN
                    RAISE EXCEPTION 'La tabla {table} requiere clave primaria para auditoría';
                END IF;
                EXECUTE format('CREATE TRIGGER kan155_health_changes AFTER INSERT OR UPDATE OR DELETE ON %s
                    FOR EACH ROW EXECUTE FUNCTION audit.health_change(%L, %L, %L)',
                    '{table}'::regclass, keys, '{patient}', '{patientLookup}');
            END
            $attach$;
            """);
}
