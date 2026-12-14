-- Stage 9f1: previously encountered persons (PEPs): the designation, requests for one, the
-- shared file's links and the alerts when a PEP turns up again (PEP-1, PEP-2, PEP-5 to PEP-7,
-- PEP-9, PEP-10). data-model.md "Previously encountered persons (PEPs)".

-- PEP-1: a Director designates a person, with a reason, and may close it later, with a reason.
-- A closed designation stays; a person can be designated again.
CREATE TABLE mcm.pep (
    id             uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id      uuid NOT NULL REFERENCES mcm.person (id),
    reason         text NOT NULL CHECK (btrim(reason) <> '' AND char_length(reason) <= 2000),
    designated_by  uuid NOT NULL REFERENCES mcm.app_user (id),
    designated_at  timestamptz NOT NULL DEFAULT now(),
    closed_by      uuid REFERENCES mcm.app_user (id),
    closed_at      timestamptz,
    close_reason   text CHECK (btrim(close_reason) <> '' AND char_length(close_reason) <= 2000),
    created_at     timestamptz NOT NULL,
    created_by     uuid,
    updated_at     timestamptz NOT NULL,
    updated_by     uuid,
    CONSTRAINT pep_closed_together CHECK ((closed_at IS NULL) = (closed_by IS NULL) AND (closed_at IS NULL) = (close_reason IS NULL))
);
CREATE UNIQUE INDEX pep_one_open_idx ON mcm.pep (person_id) WHERE closed_at IS NULL;
CREATE INDEX pep_person_idx ON mcm.pep (person_id);
SELECT mcm.enable_standard_triggers('mcm.pep');
REVOKE DELETE ON mcm.pep FROM mcm_app;

-- A merge (PER-6) moves the merged record's designation to the kept record; when the kept record
-- is already designated, the moved one is closed so there is still one open designation.
CREATE FUNCTION mcm.pep_keep_one_open()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.closed_at IS NULL AND NEW.person_id IS DISTINCT FROM OLD.person_id
       AND EXISTS (SELECT 1 FROM mcm.pep p WHERE p.person_id = NEW.person_id AND p.closed_at IS NULL AND p.id <> NEW.id) THEN
        NEW.closed_at := now();
        NEW.closed_by := coalesce(nullif(current_setting('app.user_id', true), '')::uuid, NEW.designated_by);
        NEW.close_reason := 'Merged into another record of the same person, which is designated.';
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER pep_keep_one_open
    BEFORE UPDATE OF person_id ON mcm.pep
    FOR EACH ROW EXECUTE FUNCTION mcm.pep_keep_one_open();

-- PEP-1: anyone who can see a case asks the Directors to designate someone linked to it.
CREATE TABLE mcm.pep_request (
    id            uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id     uuid NOT NULL REFERENCES mcm.person (id),
    case_id       uuid NOT NULL REFERENCES mcm.case_file (id),
    note          text NOT NULL CHECK (btrim(note) <> '' AND char_length(note) <= 2000),
    requested_by  uuid NOT NULL REFERENCES mcm.app_user (id),
    requested_at  timestamptz NOT NULL DEFAULT now(),
    created_at    timestamptz NOT NULL,
    created_by    uuid,
    updated_at    timestamptz NOT NULL,
    updated_by    uuid
);
CREATE INDEX pep_request_person_idx ON mcm.pep_request (person_id);
SELECT mcm.enable_standard_triggers('mcm.pep_request');
REVOKE UPDATE, DELETE ON mcm.pep_request FROM mcm_app;
-- Only a merge (PER-6) moves one to the kept record.
GRANT UPDATE (person_id) ON mcm.pep_request TO mcm_app;

-- PEP-5: each time a PEP is linked to a case or an inquiry; the alerts point here, and the
-- case numbers they name are read from it when shown.
CREATE TABLE mcm.pep_link (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id   uuid NOT NULL REFERENCES mcm.person (id),
    case_id     uuid REFERENCES mcm.case_file (id),
    inquiry_id  uuid REFERENCES mcm.inquiry (id),
    -- Only a protected tip source makes this link (TIP-2): told to the Directors alone.
    protected   boolean NOT NULL DEFAULT false,
    -- The tip that made a case link, when it was a tip attached to the case.
    via_inquiry_id uuid REFERENCES mcm.inquiry (id),
    linked_at   timestamptz NOT NULL DEFAULT now(),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid,
    CONSTRAINT pep_link_one CHECK ((case_id IS NULL) <> (inquiry_id IS NULL))
);
CREATE INDEX pep_link_person_idx ON mcm.pep_link (person_id);
SELECT mcm.enable_standard_triggers('mcm.pep_link');
REVOKE UPDATE, DELETE ON mcm.pep_link FROM mcm_app;
-- Only a merge (PER-6) moves one to the kept record.
GRANT UPDATE (person_id) ON mcm.pep_link TO mcm_app;

ALTER TABLE mcm.alert DROP CONSTRAINT alert_kind_check;
ALTER TABLE mcm.alert ADD CONSTRAINT alert_kind_check
    CHECK (kind IN ('access_change', 'access_lockout', 'second_factor_lockout', 'second_factor_reset', 'closure_request', 'new_tip',
                    'related_case', 'possible_match', 'pep_request', 'pep_linked'));

CREATE FUNCTION mcm.is_pep(p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (SELECT 1 FROM mcm.pep WHERE person_id = p_person AND closed_at IS NULL)
$$;

-- What a person is linked to (PEP-2): the cases they take part in, the inquiries they called
-- about or are the subject of, and the cases those inquiries (tips) are attached to.
-- protected marks a link only a protected tip source makes (TIP-2): such a link is for those
-- who may see the source.
CREATE FUNCTION mcm.person_links(p_person uuid)
RETURNS TABLE (case_id uuid, inquiry_id uuid, role text, protected boolean)
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    WITH inquiry_parts AS (
        SELECT i.id AS inquiry_id, 'caller' AS role,
               EXISTS (SELECT 1 FROM mcm.inquiry_tip tp WHERE tp.inquiry_id = i.id AND tp.source_protected) AS protected
          FROM mcm.inquiry i WHERE i.caller_person_id = p_person
        UNION ALL
        SELECT h.inquiry_id, 'subject', false
          FROM mcm.inquiry_help_request h WHERE h.subject_person_id = p_person
    )
    SELECT cp.case_id, NULL::uuid, cp.role, false
      FROM mcm.case_participant cp WHERE cp.person_id = p_person
    UNION ALL
    SELECT NULL::uuid, x.inquiry_id, x.role, x.protected FROM inquiry_parts x
    UNION ALL
    SELECT tc.case_id, NULL::uuid, 'tip', x.protected
      FROM inquiry_parts x JOIN mcm.tip_case tc ON tc.inquiry_id = x.inquiry_id
$$;

-- PEP-6, PEP-10: whether p_user is told that p_person is a PEP: anyone with a record role who
-- may see the person, never the person themself.
CREATE FUNCTION mcm.can_see_pep_flag(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.is_pep(p_person)
       AND (mcm.user_has_role(p_user, 'intake') OR mcm.user_has_role(p_user, 'case_worker') OR mcm.user_has_role(p_user, 'director'))
       AND p_person IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
       AND mcm.can_see_person(p_user, p_person)
$$;

-- PEP-6: who sees the file: Directors (all of it, closed or open), and while the designation is
-- open whoever is assigned to a case the person is linked to (the shared part). Never the person
-- themself; a protected tip source's link counts only for the Directors.
CREATE FUNCTION mcm.can_see_pep_file(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
SET jit = off
AS $$
    SELECT EXISTS (SELECT 1 FROM mcm.pep WHERE person_id = p_person)
       AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = p_person AND p.merged_into IS NULL)
       AND p_person IS DISTINCT FROM (SELECT u.person_id FROM mcm.app_user u WHERE u.id = p_user)
       AND (mcm.user_has_role(p_user, 'director')
            OR (mcm.is_pep(p_person)
                AND mcm.user_has_role(p_user, 'case_worker')
                AND EXISTS (SELECT 1 FROM mcm.person_links(p_person) l
                              JOIN mcm.case_assignment a ON a.case_id = l.case_id AND a.user_id = p_user AND a.ended_at IS NULL
                             WHERE NOT l.protected AND mcm.can_see_case(p_user, l.case_id))))
$$;

-- PEP-5: a PEP was linked to a case or an inquiry. The case's lead and assigned workers and the
-- Directors are told (naming the person's other cases), and so are the leads of the person's
-- other open cases (naming this one). A link only a protected tip source makes is told to the
-- Directors alone (TIP-2). Nobody is told about their own record. Once per person and record in
-- a transaction, unless a protected link is followed by an unprotected one.
CREATE FUNCTION mcm.pep_linked(p_person uuid, p_case uuid, p_inquiry uuid, p_protected boolean, p_via uuid DEFAULT NULL)
RETURNS void
LANGUAGE plpgsql
SET search_path = pg_catalog
SET jit = off
AS $$
DECLARE
    v_link uuid;
BEGIN
    IF p_person IS NULL OR NOT mcm.is_pep(p_person) THEN
        RETURN;
    END IF;
    IF EXISTS (SELECT 1 FROM mcm.pep_link l
                WHERE l.person_id = p_person AND l.linked_at = now()
                  AND l.case_id IS NOT DISTINCT FROM p_case AND l.inquiry_id IS NOT DISTINCT FROM p_inquiry
                  AND (p_protected OR NOT l.protected)) THEN
        RETURN;
    END IF;
    INSERT INTO mcm.pep_link (person_id, case_id, inquiry_id, protected, via_inquiry_id)
    VALUES (p_person, p_case, p_inquiry, p_protected, p_via)
    RETURNING id INTO v_link;
    INSERT INTO mcm.alert (user_id, kind, record_type, record_id)
    SELECT DISTINCT u.id, 'pep_linked', 'pep_link', v_link
      FROM mcm.app_user u
     WHERE u.status = 'active'
       AND u.person_id IS DISTINCT FROM p_person
       AND (EXISTS (SELECT 1 FROM mcm.app_user_role r WHERE r.user_id = u.id AND r.role = 'director')
            OR (NOT p_protected AND p_case IS NOT NULL
                AND EXISTS (SELECT 1 FROM mcm.case_assignment a WHERE a.case_id = p_case AND a.user_id = u.id AND a.ended_at IS NULL))
            OR (NOT p_protected
                AND EXISTS (SELECT 1 FROM mcm.person_links(p_person) l
                              JOIN mcm.case_file c ON c.id = l.case_id AND c.status <> 'closed'
                              JOIN mcm.case_assignment a ON a.case_id = l.case_id AND a.user_id = u.id
                                                         AND a.is_lead AND a.ended_at IS NULL
                             WHERE NOT l.protected AND l.case_id IS DISTINCT FROM p_case)));
END
$$;

-- Whether a row's person changed because of a merge (PER-6): the old person is now merged into
-- the new one. A merge is told about once, as a whole (mcm.person_merge_pep_check), not row by row.
CREATE FUNCTION mcm.is_merge_move(p_old uuid, p_new uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT p_old IS NOT NULL AND p_new IS NOT NULL
       AND EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = p_old AND p.merged_into = p_new)
$$;

CREATE FUNCTION mcm.case_participant_pep_check()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF TG_OP = 'UPDATE' AND (NEW.person_id IS NOT DISTINCT FROM OLD.person_id OR mcm.is_merge_move(OLD.person_id, NEW.person_id)) THEN
        RETURN NULL;
    END IF;
    -- Only a new link: a part the person already had on the case before this transaction
    -- means they were there already.
    IF NOT EXISTS (SELECT 1 FROM mcm.case_participant cp
                    WHERE cp.case_id = NEW.case_id AND cp.person_id = NEW.person_id AND cp.id <> NEW.id
                      AND cp.created_at < now()) THEN
        PERFORM mcm.pep_linked(NEW.person_id, NEW.case_id, NULL, false);
    END IF;
    RETURN NULL;
END
$$;
CREATE TRIGGER case_participant_pep_check
    AFTER INSERT OR UPDATE OF person_id ON mcm.case_participant
    FOR EACH ROW EXECUTE FUNCTION mcm.case_participant_pep_check();

-- Run at commit (deferred): an inquiry is saved before its tip details, and whether the caller is
-- a protected source (TIP-2) is known only then. The caller is read again then, so a caller
-- corrected in the same transaction isn't told about.
CREATE FUNCTION mcm.inquiry_pep_check()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF TG_OP = 'UPDATE' AND (NEW.caller_person_id IS NOT DISTINCT FROM OLD.caller_person_id
                             OR mcm.is_merge_move(OLD.caller_person_id, NEW.caller_person_id)) THEN
        RETURN NULL;
    END IF;
    IF NEW.caller_person_id IS NOT NULL
       AND EXISTS (SELECT 1 FROM mcm.inquiry i WHERE i.id = NEW.id AND i.caller_person_id = NEW.caller_person_id) THEN
        PERFORM mcm.pep_linked(NEW.caller_person_id, NULL, NEW.id,
            EXISTS (SELECT 1 FROM mcm.inquiry_tip tp WHERE tp.inquiry_id = NEW.id AND tp.source_protected));
    END IF;
    RETURN NULL;
END
$$;
CREATE CONSTRAINT TRIGGER inquiry_pep_check
    AFTER INSERT OR UPDATE OF caller_person_id ON mcm.inquiry
    DEFERRABLE INITIALLY DEFERRED
    FOR EACH ROW EXECUTE FUNCTION mcm.inquiry_pep_check();

CREATE FUNCTION mcm.inquiry_help_request_pep_check()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF TG_OP = 'UPDATE' AND (NEW.subject_person_id IS NOT DISTINCT FROM OLD.subject_person_id
                             OR mcm.is_merge_move(OLD.subject_person_id, NEW.subject_person_id)) THEN
        RETURN NULL;
    END IF;
    PERFORM mcm.pep_linked(NEW.subject_person_id, NULL, NEW.inquiry_id, false);
    RETURN NULL;
END
$$;
CREATE TRIGGER inquiry_help_request_pep_check
    AFTER INSERT OR UPDATE OF subject_person_id ON mcm.inquiry_help_request
    FOR EACH ROW EXECUTE FUNCTION mcm.inquiry_help_request_pep_check();

-- A tip attached to a case links its caller and subject to that case: once per person, and
-- protected only when being the tip's protected source is their only part in it.
CREATE FUNCTION mcm.tip_case_pep_check()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    r record;
BEGIN
    FOR r IN
        SELECT x.person, bool_and(x.protected) AS protected
          FROM (SELECT i.caller_person_id AS person,
                       EXISTS (SELECT 1 FROM mcm.inquiry_tip tp WHERE tp.inquiry_id = i.id AND tp.source_protected) AS protected
                  FROM mcm.inquiry i WHERE i.id = NEW.inquiry_id AND i.caller_person_id IS NOT NULL
                UNION ALL
                SELECT h.subject_person_id, false
                  FROM mcm.inquiry_help_request h WHERE h.inquiry_id = NEW.inquiry_id AND h.subject_person_id IS NOT NULL) x
         GROUP BY x.person
    LOOP
        PERFORM mcm.pep_linked(r.person, NEW.case_id, NULL, r.protected, NEW.inquiry_id);
    END LOOP;
    RETURN NULL;
END
$$;
CREATE TRIGGER tip_case_pep_check
    AFTER INSERT ON mcm.tip_case
    FOR EACH ROW EXECUTE FUNCTION mcm.tip_case_pep_check();

-- TIP-2: a source protected later is no longer named to anyone but the Directors: the alerts
-- about the caller's links that this tip made (to the tip itself and, as the tip's source, to
-- the cases it is attached to) are settled for everyone else.
CREATE FUNCTION mcm.inquiry_tip_pep_protect()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.source_protected AND (TG_OP = 'INSERT' OR NOT OLD.source_protected) THEN
        UPDATE mcm.alert a SET read_at = now()
          FROM mcm.pep_link l
          JOIN mcm.inquiry i ON i.id = NEW.inquiry_id
         WHERE a.kind = 'pep_linked' AND a.record_type = 'pep_link' AND a.record_id = l.id AND a.read_at IS NULL
           AND l.person_id = i.caller_person_id
           AND (l.inquiry_id = NEW.inquiry_id
                OR (l.via_inquiry_id = NEW.inquiry_id
                    AND NOT EXISTS (SELECT 1 FROM mcm.inquiry_help_request h
                                     WHERE h.inquiry_id = NEW.inquiry_id AND h.subject_person_id = l.person_id)))
           AND NOT EXISTS (SELECT 1 FROM mcm.app_user_role r WHERE r.user_id = a.user_id AND r.role = 'director');
    END IF;
    RETURN NULL;
END
$$;
CREATE TRIGGER inquiry_tip_pep_protect
    AFTER INSERT OR UPDATE OF source_protected ON mcm.inquiry_tip
    FOR EACH ROW EXECUTE FUNCTION mcm.inquiry_tip_pep_protect();

-- PEP-5: someone newly assigned to a case a PEP is linked to is told (a case opened from an
-- intake gets its participants before anyone is assigned).
CREATE FUNCTION mcm.case_assignment_pep_check()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
SET jit = off
AS $$
DECLARE
    r record;
    v_link uuid;
BEGIN
    IF NEW.ended_at IS NOT NULL OR (TG_OP = 'UPDATE' AND OLD.ended_at IS NULL) THEN
        RETURN NULL;
    END IF;
    FOR r IN
        SELECT DISTINCT pl.person_id
          FROM (SELECT cp.person_id FROM mcm.case_participant cp WHERE cp.case_id = NEW.case_id
                UNION
                SELECT x.person FROM mcm.tip_case tc
                  CROSS JOIN LATERAL (
                        SELECT i.caller_person_id AS person FROM mcm.inquiry i
                         WHERE i.id = tc.inquiry_id
                           AND NOT EXISTS (SELECT 1 FROM mcm.inquiry_tip tp WHERE tp.inquiry_id = i.id AND tp.source_protected)
                        UNION
                        SELECT h.subject_person_id FROM mcm.inquiry_help_request h WHERE h.inquiry_id = tc.inquiry_id) x
                 WHERE tc.case_id = NEW.case_id) pl(person_id)
          JOIN mcm.app_user u ON u.id = NEW.user_id
         WHERE pl.person_id IS NOT NULL AND mcm.is_pep(pl.person_id)
           AND u.status = 'active' AND u.person_id IS DISTINCT FROM pl.person_id
    LOOP
        SELECT l.id INTO v_link FROM mcm.pep_link l
         WHERE l.person_id = r.person_id AND l.case_id = NEW.case_id AND NOT l.protected AND l.linked_at = now();
        IF v_link IS NULL THEN
            INSERT INTO mcm.pep_link (person_id, case_id) VALUES (r.person_id, NEW.case_id) RETURNING id INTO v_link;
        END IF;
        INSERT INTO mcm.alert (user_id, kind, record_type, record_id)
        SELECT NEW.user_id, 'pep_linked', 'pep_link', v_link
         WHERE NOT EXISTS (SELECT 1 FROM mcm.alert a WHERE a.user_id = NEW.user_id AND a.record_id = v_link);
        v_link := NULL;
    END LOOP;
    RETURN NULL;
END
$$;
CREATE TRIGGER case_assignment_pep_check
    AFTER INSERT OR UPDATE OF ended_at ON mcm.case_assignment
    FOR EACH ROW EXECUTE FUNCTION mcm.case_assignment_pep_check();

-- PER-6, PEP-5: a merge where one record is a PEP and the other isn't brings the other's links to
-- the PEP; each that is new to the PEP is told about, once, as a merge begins (when the merged
-- record is marked, before anything moves).
CREATE FUNCTION mcm.person_merge_pep_check()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
SET jit = off
AS $$
DECLARE
    v_pep   uuid;
    v_other uuid;
    r       record;
BEGIN
    IF mcm.is_pep(NEW.merged_into) = mcm.is_pep(NEW.id) THEN
        RETURN NULL;
    END IF;
    IF mcm.is_pep(NEW.merged_into) THEN
        v_pep := NEW.merged_into;
        v_other := NEW.id;
    ELSE
        v_pep := NEW.id;
        v_other := NEW.merged_into;
    END IF;
    FOR r IN
        SELECT o.case_id, o.inquiry_id, bool_and(o.protected) AS protected
          FROM mcm.person_links(v_other) o
         WHERE NOT EXISTS (SELECT 1 FROM mcm.person_links(v_pep) p
                            WHERE p.case_id IS NOT DISTINCT FROM o.case_id AND p.inquiry_id IS NOT DISTINCT FROM o.inquiry_id)
         GROUP BY o.case_id, o.inquiry_id
    LOOP
        PERFORM mcm.pep_linked(v_pep, r.case_id, r.inquiry_id, r.protected);
    END LOOP;
    RETURN NULL;
END
$$;
CREATE TRIGGER person_merge_pep_check
    AFTER UPDATE OF merged_into ON mcm.person
    FOR EACH ROW
    WHEN (OLD.merged_into IS NULL AND NEW.merged_into IS NOT NULL)
    EXECUTE FUNCTION mcm.person_merge_pep_check();
