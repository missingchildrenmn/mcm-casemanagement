-- CASE-10: standard follow-up tasks, from templates the Administrator maintains. Each template
-- is a lookup list entry (ADM-1): its name is the task's title, its definition the task's notes.
-- When a case opens, closes or reopens, each active template for that change becomes a task on
-- the case for the lead contact (CASE-26). Opening tasks are made when the case gets its first
-- case worker (who becomes the lead), since nobody is assigned at the moment a case opens; they
-- are due counting from the day the case opened.
CREATE TABLE mcm.case_task_template (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    name        text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    definition  text,
    sort_order  integer NOT NULL DEFAULT 100,
    retired     boolean NOT NULL DEFAULT false,
    event       text NOT NULL DEFAULT 'opened' CHECK (event IN ('opened', 'closed', 'reopened')),
    due_days    integer CHECK (due_days BETWEEN 0 AND 365),
    priority    text NOT NULL DEFAULT 'normal' CHECK (priority IN ('high', 'normal', 'low')),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
SELECT mcm.enable_standard_triggers('mcm.case_task_template');
INSERT INTO mcm.case_task_template (name, definition, sort_order, event, due_days, priority) VALUES
    ('48-hour check-in', 'Check in with the reporting party two days after the case opens.', 1, 'opened', 2, 'high');

-- Which template a task came from, so a case gets each opening task once.
ALTER TABLE mcm.task ADD COLUMN template_id uuid REFERENCES mcm.case_task_template (id);
CREATE INDEX task_template_idx ON mcm.task (case_id, template_id) WHERE template_id IS NOT NULL;
