-- Feedback about the app while it is being tested (test and development databases only; the app
-- refuses it on pilot and production databases). A triage agent reads it to open GitHub issues
-- and writes back a status, an issue link and a reply the user sees in the app.
-- See deploy/runbooks/feedback-triage.md.
--
-- What is recorded besides the user's own words: when, who (their app user id and display name
-- at the time) and which page, as the page's route pattern (such as /cases/{id:guid}/timeline)
-- and component name. Never the real ids in the address, its query string or anything on the
-- page, so no client data is stored except what the user types (the form warns them not to).

CREATE TABLE mcm.feedback (
    id             uuid PRIMARY KEY DEFAULT uuidv7(),
    submitted_at   timestamptz NOT NULL DEFAULT clock_timestamp(),
    user_id        uuid NOT NULL REFERENCES mcm.app_user (id),
    user_name      text NOT NULL,
    page_route     text CHECK (length(page_route) <= 200),
    page_component text CHECK (length(page_component) <= 200),
    app_version    text CHECK (length(app_version) <= 200),
    body           text NOT NULL CHECK (btrim(body) <> '' AND length(body) <= 4000),
    -- Set by the triage agent (mcm_triage login, deploy/db/feedback-triage.sql).
    status         text NOT NULL DEFAULT 'new'
                   CHECK (status IN ('new', 'triaged', 'issue_opened', 'answered', 'closed')),
    issue_url      text CHECK (issue_url ~ '^https://github\.com/' AND length(issue_url) <= 500),
    reply          text CHECK (length(reply) <= 4000),
    replied_at     timestamptz,
    created_at     timestamptz NOT NULL,
    created_by     uuid,
    updated_at     timestamptz NOT NULL,
    updated_by     uuid
);
CREATE INDEX feedback_user ON mcm.feedback (user_id, submitted_at DESC);
CREATE INDEX feedback_status ON mcm.feedback (status, submitted_at);

-- What the user wrote, and when and where, never changes; replied_at follows the reply.
CREATE FUNCTION mcm.feedback_keep()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        NEW.submitted_at := clock_timestamp();
        NEW.status := 'new';
        NEW.issue_url := NULL;
        NEW.reply := NULL;
        NEW.replied_at := NULL;
        RETURN NEW;
    END IF;
    IF (NEW.submitted_at, NEW.user_id, NEW.user_name, NEW.page_route, NEW.page_component, NEW.app_version, NEW.body)
       IS DISTINCT FROM
       (OLD.submitted_at, OLD.user_id, OLD.user_name, OLD.page_route, OLD.page_component, OLD.app_version, OLD.body) THEN
        RAISE EXCEPTION 'Feedback can''t be changed once it is sent.' USING ERRCODE = 'check_violation';
    END IF;
    -- The triage login answers as itself (the change log records its login), never as an app user.
    IF session_user = 'mcm_triage' THEN
        PERFORM set_config('app.user_id', '', true);
        NEW.updated_by := NULL;
    END IF;
    IF NEW.reply IS DISTINCT FROM OLD.reply THEN
        NEW.replied_at := CASE WHEN nullif(btrim(NEW.reply), '') IS NULL THEN NULL ELSE clock_timestamp() END;
    ELSE
        NEW.replied_at := OLD.replied_at;
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER feedback_keep BEFORE INSERT OR UPDATE ON mcm.feedback
    FOR EACH ROW EXECUTE FUNCTION mcm.feedback_keep();

-- The body is never copied into the change log: it is free text and could hold client details
-- despite the form's warning. It can't change once sent, so the row itself is the record, and
-- deleting a row (as mcm_owner, runbook) removes the text for good.
SELECT mcm.enable_standard_triggers('mcm.feedback', 'body');

-- The app only stores and reads feedback; answering it is the triage login's job.
REVOKE UPDATE, DELETE ON mcm.feedback FROM mcm_app;
