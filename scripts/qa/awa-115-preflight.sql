-- Ejecutar con psql -X -qAt sobre una copia autorizada. Emite un solo JSON agregado.
-- La reconciliación global de llaves de Auth está en kan-122-email-reconciliation-readonly.sql.
\set ON_ERROR_STOP on

BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL statement_timeout = '60s';
SET LOCAL lock_timeout = '3s';
SET LOCAL search_path = pg_catalog;
-- No elude RLS. Hace fallar la consulta si el rol tiene una vista filtrada.
SET LOCAL row_security = off;

WITH profile_auth AS MATERIALIZED (
    SELECT p.id, p.user_id, p.status = 'Activo' AND p.deleted_at IS NULL AS profile_active,
           NULLIF(btrim(p.document_number), '') IS NOT NULL AS has_document,
           u."Id" IS NOT NULL AS auth_exists,
           u."NormalizedEmail" AS stored_key,
           NULLIF(btrim(u."Email"), '') IS NOT NULL AS auth_has_email,
           u."EmailConfirmed" IS TRUE AS confirmed,
           u."IsActive" IS TRUE AND u."DeletionRequestedAt" IS NULL AND u."PurgedAt" IS NULL AS auth_active,
           NULLIF(u."PasswordHash", '') IS NOT NULL AS has_password,
           upper(normalize(NULLIF(btrim(p.email, U&'\0009\000A\000B\000C\000D\0020\0085\00A0\1680'
               || U&'\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200A\2028\2029\202F\205F\3000'), ''), NFC)) AS profile_key,
           EXISTS (
               SELECT 1 FROM auth."UserApplications" g
               JOIN auth."Applications" a ON a."Id" = g."ApplicationId"
               WHERE g."UserId" = p.user_id AND a."Code" = 'app' AND a."IsActive" AND NOT g."IsSuspended"
           ) AS app_granted
    FROM app.patient_profiles p
    LEFT JOIN auth."Users" u ON u."Id" = p.user_id
), identity_counts AS (
    SELECT count(*) AS all_profiles,
           count(*) FILTER (WHERE profile_active) AS active_profiles,
           count(*) FILTER (WHERE profile_active AND has_document) AS active_profiles_with_document,
           count(*) FILTER (WHERE profile_active AND profile_key IS NULL) AS active_profiles_without_profile_email,
           count(*) FILTER (WHERE profile_active AND user_id IS NULL) AS active_profiles_without_account_link,
           count(*) FILTER (WHERE user_id IS NOT NULL AND NOT auth_exists) AS broken_account_links,
           count(*) FILTER (WHERE profile_active AND auth_exists AND NOT auth_has_email) AS active_links_without_auth_email,
           count(*) FILTER (WHERE profile_active AND auth_exists AND NULLIF(stored_key, '') IS NULL) AS active_links_without_auth_key,
           count(*) FILTER (WHERE profile_active AND auth_exists AND auth_has_email AND NOT confirmed) AS active_links_email_unconfirmed,
           count(*) FILTER (WHERE profile_active AND auth_exists AND NOT has_password) AS active_links_without_password,
           count(*) FILTER (WHERE profile_active AND auth_exists AND NOT auth_active) AS active_links_with_unavailable_account,
           count(*) FILTER (WHERE profile_active AND auth_exists AND NOT app_granted) AS active_links_without_app_grant,
           count(*) FILTER (WHERE profile_active AND profile_key IS NOT NULL AND NULLIF(stored_key, '') IS NOT NULL
                            AND profile_key <> stored_key) AS active_links_approximate_profile_key_disagreements
    FROM profile_auth
), collisions AS (
    SELECT 'profile_email' AS kind, count(*) AS members FROM profile_auth
    WHERE profile_active AND profile_key IS NOT NULL GROUP BY profile_key HAVING count(*) > 1
    UNION ALL
    SELECT 'account_link', count(*) FROM profile_auth
    WHERE user_id IS NOT NULL GROUP BY user_id HAVING count(*) > 1
), collision_counts AS (
    SELECT count(*) FILTER (WHERE kind = 'profile_email') AS active_profile_candidate_email_groups,
           coalesce(sum(members) FILTER (WHERE kind = 'profile_email'), 0) AS active_profiles_in_candidate_email_groups,
           count(*) FILTER (WHERE kind = 'account_link') AS shared_account_links
    FROM collisions
), enrollments AS MATERIALIZED (
    SELECT e.id, e.patient_id, e.status, t.total_weeks,
           t.id IS NULL AS missing_template, p.id IS NULL AS missing_profile
    FROM app.program_enrollments e
    LEFT JOIN app.program_templates t ON t.id = e.template_id
    LEFT JOIN profile_auth p ON p.id = e.patient_id
), enrollment_counts AS (
    SELECT count(*) AS total, count(DISTINCT patient_id) AS patients,
           count(*) FILTER (WHERE status = 'Active') AS active,
           count(*) FILTER (WHERE status = 'Paused') AS paused,
           count(*) FILTER (WHERE status = 'Completed') AS completed,
           count(*) FILTER (WHERE status = 'Withdrawn') AS withdrawn,
           count(*) FILTER (WHERE status = 'PendingAssignment') AS pending_assignment,
           count(*) FILTER (WHERE total_weeks = 83) AS total_83_weeks,
           count(*) FILTER (WHERE total_weeks = 83 AND status = 'Active') AS active_83_weeks,
           count(*) FILTER (WHERE missing_template) AS broken_template_links,
           count(*) FILTER (WHERE missing_profile) AS broken_profile_links
    FROM enrollments
), xp AS (
    SELECT coalesce(sum(entries), 0) AS total, count(patient_id) AS patients,
           coalesce(sum(points), 0) AS total_amount,
           coalesce(sum(max_balance) FILTER (WHERE patient_id IS NOT NULL), 0) AS total_patient_legacy_balance,
           coalesce(sum(orphaned), 0) AS broken_enrollment_links
    FROM (
        SELECT e.patient_id, count(*) AS entries, sum(x.amount) AS points, max(x.balance_after) AS max_balance,
               count(*) FILTER (WHERE e.id IS NULL) AS orphaned
        FROM app.xp_ledger x LEFT JOIN enrollments e ON e.id = x.enrollment_id GROUP BY e.patient_id
    ) patient_xp
), streak AS (
    SELECT count(*) AS total, count(DISTINCT e.patient_id) AS patients,
           coalesce(sum(s.current_streak), 0) AS total_current,
           coalesce(sum(s.longest_streak), 0) AS total_longest,
           count(*) FILTER (WHERE e.id IS NULL) AS broken_enrollment_links
    FROM app.streak_states s LEFT JOIN enrollments e ON e.id = s.enrollment_id
), protocol_rewards AS (
    SELECT count(*) AS total, count(DISTINCT patient_id) AS patients,
           coalesce(sum(amount), 0) AS total_amount
    FROM app.protocol_reward_entries
), current_receipt_pairs AS (
    -- Evidencia estructural, no valida los códigos legales configurados en la API.
    SELECT person_id, locale
    FROM (
        SELECT c.person_id, r.locale, d.id AS document_id,
               CASE
                   WHEN r.scope = 'account-terms' OR (r.scope = d.code AND d.code = 'paid-demo-terms-' || r.locale) THEN 'terms'
                   WHEN r.scope = 'account-privacy' OR (r.scope = d.code AND d.code = 'paid-demo-privacy-' || r.locale) THEN 'privacy'
               END AS kind
        FROM app.consent c
        JOIN profile_auth p ON p.id = c.person_id
        JOIN app.legal_document_acceptances r ON r.id = c.acceptance_id AND r.user_id = p.user_id
        JOIN erp.legal_document_versions v ON v.id = r.legal_document_version_id
        JOIN erp.legal_documents d ON d.id = v.document_id AND d.current_version_id = v.id
        WHERE r.withdrawn_at IS NULL AND v.is_published AND r.locale IN ('es', 'en')
    ) receipts
    WHERE kind IS NOT NULL
    GROUP BY person_id, locale
    HAVING count(DISTINCT kind) = 2 AND count(DISTINCT document_id) >= 2
), readiness AS (
    SELECT CASE
        WHEN p.profile_active IS DISTINCT FROM TRUE THEN 'profile_unavailable'
        WHEN NOT p.auth_exists OR NOT p.auth_active OR NOT p.app_granted OR NOT p.auth_has_email
          OR NULLIF(p.stored_key, '') IS NULL THEN 'identity_needs_review'
        WHEN person.patient_id IS NULL THEN 'canonical_person_missing'
        WHEN s.submission_id IS NULL THEN 'canonical_screening_missing'
        WHEN NOT s.answers_complete THEN 'latest_screening_incomplete'
        WHEN NOT EXISTS (SELECT 1 FROM current_receipt_pairs r WHERE r.person_id = p.id)
            THEN 'current_receipt_pair_not_observed'
        WHEN 1 IN (s.par_q_1, s.par_q_2, s.par_q_3, s.par_q_4, s.par_q_5, s.par_q_6, s.par_q_7,
                   s.nqs_1, s.nqs_2, s.nqs_3, s.nqs_4, s.nqs_5, s.nqs_6)
             AND review.decision IS DISTINCT FROM 'Approved' THEN 'latest_screening_review_not_approved'
        ELSE 'requires_runtime_validation'
    END AS checkpoint, person.goal
    FROM enrollments e
    LEFT JOIN profile_auth p ON p.id = e.patient_id
    LEFT JOIN app.person person ON person.patient_id = p.id
    LEFT JOIN LATERAL (
        SELECT s.submission_id, s.answers_complete, s.par_q_1, s.par_q_2, s.par_q_3, s.par_q_4, s.par_q_5, s.par_q_6, s.par_q_7,
               s.nqs_1, s.nqs_2, s.nqs_3, s.nqs_4, s.nqs_5, s.nqs_6
        FROM app.screening s WHERE s.person_id = person.patient_id
        ORDER BY s.recorded_at DESC, s.submission_id DESC LIMIT 1
    ) s ON true
    LEFT JOIN LATERAL (
        SELECT r.decision FROM app.professional_review r
        WHERE r.person_id = person.patient_id AND r.submission_id = s.submission_id
        ORDER BY r.reviewed_at DESC, r.id DESC LIMIT 1
    ) review ON true
    WHERE e.status = 'Active' AND e.total_weeks = 83
), readiness_counts AS (
    SELECT count(*) FILTER (WHERE checkpoint = 'profile_unavailable') AS profile_unavailable,
           count(*) FILTER (WHERE checkpoint = 'identity_needs_review') AS identity_needs_review,
           count(*) FILTER (WHERE checkpoint = 'canonical_person_missing') AS canonical_person_missing,
           count(*) FILTER (WHERE checkpoint = 'canonical_screening_missing') AS canonical_screening_missing,
           count(*) FILTER (WHERE checkpoint = 'latest_screening_incomplete') AS latest_screening_incomplete,
           count(*) FILTER (WHERE checkpoint = 'current_receipt_pair_not_observed') AS current_receipt_pair_not_observed,
           count(*) FILTER (WHERE checkpoint = 'latest_screening_review_not_approved') AS latest_screening_review_not_approved,
           count(*) FILTER (WHERE checkpoint = 'requires_runtime_validation') AS requires_runtime_validation
    FROM readiness
), active_goal_coverage AS (
    SELECT count(*) FILTER (WHERE goal IS NULL) AS no_canonical_goal,
           count(*) FILTER (WHERE goal = 'LoseWeight') AS lose_weight,
           count(*) FILTER (WHERE goal = 'GainMuscle') AS gain_muscle,
           count(*) FILTER (WHERE goal = 'Tone') AS tone
    FROM readiness
)
SELECT jsonb_build_object(
    'report_version', 1,
    'identity', to_jsonb(identity_counts) || to_jsonb(collision_counts) || jsonb_build_object(
        'auth_normalized_email_unique_index_ready', EXISTS (
            SELECT 1 FROM pg_index i
            JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0] AND a.attname = 'NormalizedEmail'
            WHERE i.indexrelid = to_regclass('auth."UX_Users_NormalizedEmail"')
              AND i.indrelid = 'auth."Users"'::regclass AND i.indisunique AND i.indisvalid AND i.indisready
              AND i.indnkeyatts = 1 AND (i.indpred IS NULL OR pg_get_expr(i.indpred, i.indrelid) = '("NormalizedEmail" IS NOT NULL)')
        ),
        'active_unlinked_profiles_with_auth_email_candidate', (
            SELECT count(*) FROM profile_auth p WHERE p.profile_active AND p.user_id IS NULL AND EXISTS (
                SELECT 1 FROM auth."Users" u WHERE u."NormalizedEmail" = p.profile_key
            )
        )
    ),
    'legacy', jsonb_build_object(
        'enrollments', to_jsonb(enrollment_counts),
        'program_weeks', (SELECT count(*) FROM app.program_weeks),
        'daily_checkins', (SELECT count(*) FROM app.daily_checkins),
        'task_completions', (SELECT count(*) FROM app.task_completions),
        'streak_freezes', (SELECT count(*) FROM app.streak_freezes),
        'nutrition_plan_assignments', (SELECT count(*) FROM app.nutrition_plan_assignments),
        'xp', to_jsonb(xp), 'streak', to_jsonb(streak)
    ),
    'canonical', jsonb_build_object(
        'person', (SELECT count(*) FROM app.person),
        'consent', (SELECT count(*) FROM app.consent),
        'consent_owner_mismatches', (
            SELECT count(*) FROM app.consent c
            LEFT JOIN app.legal_document_acceptances r ON r.id = c.acceptance_id
            LEFT JOIN profile_auth p ON p.id = c.person_id
            WHERE r.id IS NULL OR p.id IS NULL OR p.user_id IS DISTINCT FROM r.user_id
        ),
        'screening', (SELECT count(*) FROM app.screening),
        'daily_log', (SELECT count(*) FROM app.daily_log),
        'engine_params', (SELECT count(*) FROM app.engine_params),
        'plan_snapshot', (SELECT count(*) FROM app.plan_snapshot),
        'engine_event', (SELECT count(*) FROM app.engine_event),
        'audit_log', (SELECT count(*) FROM app.audit_log),
        'professional_review', (SELECT count(*) FROM app.professional_review),
        'protocol_rewards', to_jsonb(protocol_rewards)
    ),
    'active_83w_goal_coverage', to_jsonb(active_goal_coverage),
    'active_83w_replan_checkpoint', to_jsonb(readiness_counts)
) AS reconciliation_inventory
FROM identity_counts CROSS JOIN collision_counts CROSS JOIN enrollment_counts CROSS JOIN xp CROSS JOIN streak
CROSS JOIN protocol_rewards CROSS JOIN active_goal_coverage CROSS JOIN readiness_counts;

ROLLBACK;
