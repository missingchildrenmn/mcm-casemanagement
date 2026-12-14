-- Stage 9a (second part): who interpreted on an activity (ACT-4). data-model.md "activity".
-- An interpreter is either someone on MCM's team (a person record) or an outside interpreter
-- named in words; the language is optional.

ALTER TABLE mcm.activity
    ADD COLUMN interpreter_used        boolean NOT NULL DEFAULT false,
    ADD COLUMN interpreter_language_id uuid REFERENCES mcm.language (id),
    ADD COLUMN interpreter_person_id   uuid REFERENCES mcm.person (id),
    ADD COLUMN interpreter_name        text,
    ADD CONSTRAINT activity_interpreter_check CHECK (
        interpreter_used
        OR (interpreter_language_id IS NULL AND interpreter_person_id IS NULL AND interpreter_name IS NULL)),
    ADD CONSTRAINT activity_interpreter_one_check CHECK (
        interpreter_person_id IS NULL OR interpreter_name IS NULL);

CREATE INDEX activity_interpreter_person_idx ON mcm.activity (interpreter_person_id)
    WHERE interpreter_person_id IS NOT NULL;
