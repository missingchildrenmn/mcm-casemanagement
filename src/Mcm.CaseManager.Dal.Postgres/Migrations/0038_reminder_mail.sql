-- Stage 10c: content-free reminder emails (TASK-3, HOME-4, TEAM-15, VOL-7). data-model.md "Reminder emails".

-- What was emailed to whom and when, so a reminder isn't sent twice and alert emails are spaced
-- out. Kinds: alerts (new alerts, HOME-4), daily (tasks due or overdue, TASK-3), renewals
-- (certifications or screenings to renew, TEAM-15; at most weekly), hours (the monthly "log
-- your hours" reminder, VOL-7). Holds no message text: every email is content-free.
CREATE TABLE mcm.reminder_log (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    user_id     uuid NOT NULL REFERENCES mcm.app_user (id),
    kind        text NOT NULL CHECK (kind IN ('alerts', 'daily', 'renewals', 'hours')),
    sent_at     timestamptz NOT NULL DEFAULT now(),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
CREATE INDEX reminder_log_user_idx ON mcm.reminder_log (user_id, kind, sent_at);
SELECT mcm.enable_standard_triggers('mcm.reminder_log');
REVOKE UPDATE, DELETE ON mcm.reminder_log FROM mcm_app;

-- The Administrator turns each kind on or off (ADM-1). Alert and task emails start on; the
-- monthly hours reminder starts off (VOL-7).
INSERT INTO mcm.setting (name, value) VALUES
    ('mail_alerts', 'true'), ('mail_task_reminders', 'true'), ('mail_hours_reminder', 'false')
ON CONFLICT (name) DO NOTHING;
