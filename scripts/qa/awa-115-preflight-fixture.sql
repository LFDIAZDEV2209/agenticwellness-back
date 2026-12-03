-- Fixture desechable para test_awa115_preflight.py. No ejecutar fuera de esa BD.
CREATE SCHEMA auth;
CREATE SCHEMA app;
CREATE SCHEMA erp;
CREATE FUNCTION app.fixture_id(n integer) RETURNS uuid LANGUAGE sql IMMUTABLE AS
    $$ SELECT ('00000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid $$;

CREATE TABLE auth."Users" (
    "Id" uuid PRIMARY KEY, "Email" text, "NormalizedEmail" text, "EmailConfirmed" bool,
    "IsActive" bool, "DeletionRequestedAt" timestamptz, "PurgedAt" timestamptz, "PasswordHash" text
);
CREATE UNIQUE INDEX "UX_Users_NormalizedEmail" ON auth."Users" ("NormalizedEmail") WHERE "NormalizedEmail" IS NOT NULL;
CREATE TABLE auth."Applications" ("Id" uuid PRIMARY KEY, "Code" text, "IsActive" bool);
CREATE TABLE auth."UserApplications" ("UserId" uuid, "ApplicationId" uuid, "IsSuspended" bool);
CREATE TABLE app.patient_profiles (id uuid PRIMARY KEY, user_id uuid, status text, deleted_at timestamptz, document_number text, email text);
CREATE TABLE app.program_templates (id uuid PRIMARY KEY, total_weeks int);
CREATE TABLE app.program_enrollments (id uuid PRIMARY KEY, patient_id uuid, status text, template_id uuid);
CREATE TABLE app.program_weeks (enrollment_id uuid);
CREATE TABLE app.daily_checkins (enrollment_id uuid);
CREATE TABLE app.task_completions (enrollment_id uuid);
CREATE TABLE app.xp_ledger (enrollment_id uuid, amount int, balance_after int);
CREATE TABLE app.streak_states (enrollment_id uuid, current_streak int, longest_streak int);
CREATE TABLE app.streak_freezes (enrollment_id uuid);
CREATE TABLE app.nutrition_plan_assignments (patient_id uuid);
CREATE TABLE app.protocol_reward_entries (patient_id uuid, amount int);
CREATE TABLE app.person (patient_id uuid PRIMARY KEY, goal text);
CREATE TABLE app.screening (
    person_id uuid, submission_id uuid, recorded_at timestamptz, answers_complete bool, par_q_1 smallint,
    par_q_2 smallint DEFAULT 0, par_q_3 smallint DEFAULT 0, par_q_4 smallint DEFAULT 0, par_q_5 smallint DEFAULT 0,
    par_q_6 smallint DEFAULT 0, par_q_7 smallint DEFAULT 0, nqs_1 smallint DEFAULT 0, nqs_2 smallint DEFAULT 0,
    nqs_3 smallint DEFAULT 0, nqs_4 smallint DEFAULT 0, nqs_5 smallint DEFAULT 0, nqs_6 smallint DEFAULT 0
);
CREATE TABLE app.professional_review (id uuid, person_id uuid, submission_id uuid, reviewed_at timestamptz, decision text);
CREATE TABLE app.consent (person_id uuid, acceptance_id uuid);
CREATE TABLE app.legal_document_acceptances (id uuid PRIMARY KEY, user_id uuid, locale text, scope text, withdrawn_at timestamptz, legal_document_version_id uuid);
CREATE TABLE erp.legal_documents (id uuid PRIMARY KEY, code text, current_version_id uuid);
CREATE TABLE erp.legal_document_versions (id uuid PRIMARY KEY, document_id uuid, is_published bool);
CREATE TABLE app.daily_log (person_id uuid);
CREATE TABLE app.engine_params (id uuid);
CREATE TABLE app.plan_snapshot (person_id uuid);
CREATE TABLE app.engine_event (person_id uuid);
CREATE TABLE app.audit_log (person_id uuid);

INSERT INTO auth."Users" ("Id", "Email", "NormalizedEmail", "EmailConfirmed", "IsActive", "PasswordHash")
SELECT app.fixture_id(i + 100), format('patient%s@example.invalid', i),
       CASE WHEN i <> 9 THEN format('PATIENT%s@EXAMPLE.INVALID', i) END,
       i <> 10, true, CASE WHEN i <> 10 THEN 'synthetic-password-hash' END
FROM generate_series(1, 12) i;
INSERT INTO auth."Applications" VALUES (app.fixture_id(200), 'app', true);
INSERT INTO auth."UserApplications"
SELECT "Id", app.fixture_id(200), "Id" = app.fixture_id(110) FROM auth."Users";

INSERT INTO app.patient_profiles
SELECT app.fixture_id(i),
       CASE WHEN i NOT IN (2, 12) THEN app.fixture_id(i + 100) END,
       CASE WHEN i = 8 THEN 'Inactivo' ELSE 'Activo' END,
       CASE WHEN i = 8 THEN '2026-11-25T12:00:00Z'::timestamptz END,
       CASE WHEN i <> 12 THEN 'synthetic-document-' || i END,
       CASE WHEN i = 11 THEN NULL WHEN i = 12 THEN E' \tPATIENT3@example.invalid ' ELSE format('patient%s@example.invalid', i) END
FROM generate_series(1, 12) i;
INSERT INTO app.program_templates VALUES (app.fixture_id(300), 83), (app.fixture_id(301), 8);
INSERT INTO app.program_enrollments
SELECT app.fixture_id(i + 400), app.fixture_id(i), CASE WHEN i = 11 THEN 'Paused' ELSE 'Active' END,
       app.fixture_id(CASE WHEN i = 12 THEN 301 ELSE 300 END)
FROM generate_series(1, 12) i;
INSERT INTO app.program_weeks VALUES (app.fixture_id(401)), (app.fixture_id(402));
INSERT INTO app.daily_checkins VALUES (app.fixture_id(401));
INSERT INTO app.task_completions VALUES (app.fixture_id(401));
INSERT INTO app.streak_freezes VALUES (app.fixture_id(401));
INSERT INTO app.nutrition_plan_assignments VALUES (app.fixture_id(1));
INSERT INTO app.xp_ledger VALUES (app.fixture_id(401), 40, 40), (app.fixture_id(401), 5, 45), (app.fixture_id(402), 17, 17);
INSERT INTO app.streak_states VALUES (app.fixture_id(401), 4, 6), (app.fixture_id(402), 3, 8);
INSERT INTO app.protocol_reward_entries VALUES (app.fixture_id(1), 10);
INSERT INTO app.person VALUES
    (app.fixture_id(1), 'LoseWeight'), (app.fixture_id(4), 'GainMuscle'), (app.fixture_id(5), 'Tone'),
    (app.fixture_id(6), 'Tone'), (app.fixture_id(7), 'Tone');

INSERT INTO app.screening (person_id, submission_id, recorded_at, answers_complete, par_q_1) VALUES
    (app.fixture_id(1), app.fixture_id(501), '2026-11-25T12:00:00Z', true, 1),
    (app.fixture_id(5), app.fixture_id(505), '2026-11-24T12:00:00Z', true, 0),
    (app.fixture_id(5), app.fixture_id(506), '2026-11-24T12:00:00Z', false, NULL),
    (app.fixture_id(6), app.fixture_id(507), '2026-11-25T12:00:00Z', true, 0),
    (app.fixture_id(7), app.fixture_id(508), '2026-11-25T12:00:00Z', true, 1);
INSERT INTO app.professional_review VALUES
    (app.fixture_id(601), app.fixture_id(1), app.fixture_id(501), '2026-11-25T12:00:01Z', 'Approved'),
    (app.fixture_id(602), app.fixture_id(7), app.fixture_id(508), '2026-11-25T12:00:01Z', 'Approved'),
    (app.fixture_id(603), app.fixture_id(7), app.fixture_id(508), '2026-11-25T12:00:01Z', 'Rejected');

INSERT INTO erp.legal_documents VALUES
    (app.fixture_id(701), 'terms-es', app.fixture_id(801)), (app.fixture_id(702), 'privacy-es', app.fixture_id(802));
INSERT INTO erp.legal_document_versions VALUES
    (app.fixture_id(801), app.fixture_id(701), true), (app.fixture_id(802), app.fixture_id(702), true);
INSERT INTO app.legal_document_acceptances
SELECT app.fixture_id(900 + i * 10 + j), app.fixture_id(i + 100), 'es',
       CASE WHEN j = 1 THEN 'account-terms' ELSE 'account-privacy' END,
       CASE WHEN j = 2 AND i = 6 THEN '2026-11-25T12:00:00Z'::timestamptz END,
       app.fixture_id(800 + j)
FROM unnest(ARRAY[1, 6, 7]) i CROSS JOIN generate_series(1, 2) j;
INSERT INTO app.consent
SELECT app.fixture_id(i), app.fixture_id(900 + i * 10 + j)
FROM unnest(ARRAY[1, 6, 7]) i CROSS JOIN generate_series(1, 2) j;
INSERT INTO app.engine_params VALUES (app.fixture_id(1000));
INSERT INTO app.plan_snapshot VALUES (app.fixture_id(1));
INSERT INTO app.engine_event VALUES (app.fixture_id(1));
INSERT INTO app.audit_log VALUES (app.fixture_id(1));

CREATE ROLE fixture_limited;
GRANT USAGE ON SCHEMA auth, app, erp TO fixture_limited;
GRANT SELECT ON ALL TABLES IN SCHEMA auth, app, erp TO fixture_limited;
ALTER TABLE app.patient_profiles ENABLE ROW LEVEL SECURITY;
CREATE POLICY fixture_empty ON app.patient_profiles FOR SELECT TO fixture_limited USING (false);
