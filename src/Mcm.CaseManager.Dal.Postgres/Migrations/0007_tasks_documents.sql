-- Stage 4: tasks (TASK-1, TASK-2) and documents (DOC-1 to DOC-4, DOC-7 to DOC-9, SEC-10).
-- data-model.md "Work on inquiries and cases" (task) and "Documents".

-- ---------------------------------------------------------------------------------------------
-- Tasks. Linked to at most one record (person, inquiry or case); referrals and publicity come
-- with their own stages. A linked task is visible to everyone who may see the record; an
-- unlinked one to its owner, whoever created it, and Directors.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.task (
    id               uuid PRIMARY KEY DEFAULT uuidv7(),
    title            text NOT NULL CHECK (btrim(title) <> ''),
    notes            text,
    owner_user_id    uuid NOT NULL REFERENCES mcm.app_user (id),
    due_on           date,
    priority         text NOT NULL DEFAULT 'normal' CHECK (priority IN ('high', 'normal', 'low')),
    status           text NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'done', 'cancelled')),
    person_id        uuid REFERENCES mcm.person (id),
    inquiry_id       uuid REFERENCES mcm.inquiry (id),
    case_id          uuid REFERENCES mcm.case_file (id),
    created_by_user  uuid REFERENCES mcm.app_user (id),
    completed_at     timestamptz,
    completed_by     uuid REFERENCES mcm.app_user (id),
    completion_note  text,
    created_at       timestamptz NOT NULL,
    created_by       uuid,
    updated_at       timestamptz NOT NULL,
    updated_by       uuid,
    CHECK (num_nonnulls(person_id, inquiry_id, case_id) <= 1),
    CHECK ((status = 'open') = (completed_at IS NULL))
);
CREATE INDEX task_owner_idx ON mcm.task (owner_user_id) WHERE status = 'open';
CREATE INDEX task_person_idx ON mcm.task (person_id);
CREATE INDEX task_inquiry_idx ON mcm.task (inquiry_id);
CREATE INDEX task_case_idx ON mcm.task (case_id);
SELECT mcm.enable_standard_triggers('mcm.task');

CREATE FUNCTION mcm.can_see_task(p_user uuid, p_task uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1
          FROM mcm.task t
         WHERE t.id = p_task
           AND CASE
                   WHEN t.case_id IS NOT NULL THEN mcm.can_see_case(p_user, t.case_id)
                   WHEN t.inquiry_id IS NOT NULL THEN mcm.can_see_inquiry(p_user, t.inquiry_id)
                   WHEN t.person_id IS NOT NULL THEN mcm.can_see_person(p_user, t.person_id)
                   ELSE t.owner_user_id = p_user OR t.created_by_user = p_user
                        OR mcm.user_has_role(p_user, 'director')
               END)
$$;

-- Whoever can see a task can work on it (update, complete, reassign).
CREATE FUNCTION mcm.can_edit_task(p_user uuid, p_task uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.can_see_task(p_user, p_task)
$$;

-- ---------------------------------------------------------------------------------------------
-- Documents. Metadata in mcm.document; the bytes (IDocumentStore's
-- PostgreSQL store, in mcm.document_chunk), so listing documents never reads file bytes. The bytes are kept out of
-- the change log (the SHA-256 on the document row is what shows they are unchanged, DOC-4).
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.document (
    id               uuid PRIMARY KEY DEFAULT uuidv7(),
    file_name        text NOT NULL CHECK (btrim(file_name) <> ''),
    content_type     text NOT NULL,
    size_bytes       bigint NOT NULL CHECK (size_bytes >= 0),
    sha256           bytea CHECK (sha256 IS NULL OR length(sha256) = 32),
    description      text,
    source           text,
    document_date    date,
    classification   text NOT NULL DEFAULT 'standard' CHECK (classification IN ('standard', 'sensitive')),
    uploaded_by      uuid REFERENCES mcm.app_user (id),
    uploaded_at      timestamptz NOT NULL DEFAULT now(),
    created_at       timestamptz NOT NULL,
    created_by       uuid,
    updated_at       timestamptz NOT NULL,
    updated_by       uuid
);
SELECT mcm.enable_standard_triggers('mcm.document');

-- The bytes in chunks of up to 1 MB, in order. Chunks keep each row (and each change-log
-- trigger call, which turns the row into JSON before leaving the bytes out) small, so a large
-- upload never needs the whole file in memory at once.
CREATE TABLE mcm.document_chunk (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    document_id  uuid NOT NULL REFERENCES mcm.document (id),
    seq          integer NOT NULL CHECK (seq >= 0),
    data         bytea NOT NULL,
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid,
    UNIQUE (document_id, seq)
);
SELECT mcm.enable_standard_triggers('mcm.document_chunk', 'data');

-- File bytes never change once stored (DOC-4). Destroying records (RET-3) will get its own path.
REVOKE UPDATE, DELETE ON mcm.document_chunk FROM mcm_app;

CREATE TABLE mcm.document_link (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    document_id  uuid NOT NULL REFERENCES mcm.document (id),
    person_id    uuid REFERENCES mcm.person (id),
    inquiry_id   uuid REFERENCES mcm.inquiry (id),
    case_id      uuid REFERENCES mcm.case_file (id),
    linked_by    uuid REFERENCES mcm.app_user (id),
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid,
    CHECK (num_nonnulls(person_id, inquiry_id, case_id) = 1)
);
CREATE UNIQUE INDEX document_link_unique_idx
    ON mcm.document_link (document_id, coalesce(person_id, inquiry_id, case_id));
CREATE INDEX document_link_person_idx ON mcm.document_link (person_id);
CREATE INDEX document_link_inquiry_idx ON mcm.document_link (inquiry_id);
CREATE INDEX document_link_case_idx ON mcm.document_link (case_id);
SELECT mcm.enable_standard_triggers('mcm.document_link');

CREATE FUNCTION mcm.can_see_link(p_user uuid, p_person uuid, p_inquiry uuid, p_case uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE
               WHEN p_case IS NOT NULL THEN mcm.can_see_case(p_user, p_case)
               WHEN p_inquiry IS NOT NULL THEN mcm.can_see_inquiry(p_user, p_inquiry)
               WHEN p_person IS NOT NULL THEN mcm.can_see_person(p_user, p_person)
               ELSE false
           END
$$;

-- A document is visible to someone who can see at least one record it is linked to.
CREATE FUNCTION mcm.can_see_document(p_user uuid, p_document uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1 FROM mcm.document_link l
         WHERE l.document_id = p_document
           AND mcm.can_see_link(p_user, l.person_id, l.inquiry_id, l.case_id))
$$;

CREATE FUNCTION mcm.can_edit_document(p_user uuid, p_document uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.can_see_document(p_user, p_document)
$$;

-- DOC-9: the largest file accepted, in megabytes (the Administrator's screen comes in stage 5).
INSERT INTO mcm.setting (name, value) VALUES ('max_upload_mb', '100');
