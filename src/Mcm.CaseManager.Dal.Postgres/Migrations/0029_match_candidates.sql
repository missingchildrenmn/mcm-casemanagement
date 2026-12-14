-- Stage 9e2: the cross-case match check (LINK-2) and the Directors' possible-connections review
-- (LINK-3, LINK-6). data-model.md "Connections between cases".

-- A pair of person records that may be the same person. Each pair is stored once
-- (person_a < person_b). status: open (waiting for a Director), same_person, related_cases,
-- not_same. A "not the same person" pair is opened again only when a new identifier matches.
CREATE TABLE mcm.match_candidate (
    id              uuid PRIMARY KEY DEFAULT uuidv7(),
    person_a        uuid NOT NULL REFERENCES mcm.person (id),
    person_b        uuid NOT NULL REFERENCES mcm.person (id),
    score           real NOT NULL,
    name_similarity real NOT NULL,
    -- What matched besides the name, sorted: phone, email, address, social, plate, date_of_birth, age.
    matched_on      text[] NOT NULL,
    first_found_at  timestamptz NOT NULL DEFAULT now(),
    last_found_at   timestamptz NOT NULL DEFAULT now(),
    status          text NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'same_person', 'related_cases', 'not_same')),
    decided_by      uuid REFERENCES mcm.app_user (id),
    decided_at      timestamptz,
    note            text CHECK (char_length(note) <= 2000),
    created_at      timestamptz NOT NULL,
    created_by      uuid,
    updated_at      timestamptz NOT NULL,
    updated_by      uuid,
    CONSTRAINT match_candidate_ordered CHECK (person_a < person_b),
    CONSTRAINT match_candidate_decided CHECK ((status = 'open') = (decided_at IS NULL) AND (decided_at IS NULL) = (decided_by IS NULL)),
    UNIQUE (person_a, person_b)
);
CREATE INDEX match_candidate_open_idx ON mcm.match_candidate (status, last_found_at);
CREATE INDEX match_candidate_b_idx ON mcm.match_candidate (person_b);
SELECT mcm.enable_standard_triggers('mcm.match_candidate');
REVOKE DELETE ON mcm.match_candidate FROM mcm_app;

-- The alert to Directors about a new (or reopened) possible connection.
ALTER TABLE mcm.alert DROP CONSTRAINT alert_kind_check;
ALTER TABLE mcm.alert ADD CONSTRAINT alert_kind_check
    CHECK (kind IN ('access_change', 'access_lockout', 'second_factor_lockout', 'second_factor_reset', 'closure_request', 'new_tip',
                    'related_case', 'possible_match'));

-- A person's names: their own and their other names.
CREATE FUNCTION mcm.person_names(p_person uuid)
RETURNS SETOF text
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT concat_ws(' ', nullif(p.given_name, ''), nullif(p.family_name, '')) FROM mcm.person p WHERE p.id = p_person
    UNION
    SELECT a.name FROM mcm.person_alias a WHERE a.person_id = p_person
$$;

-- Two people already on one case or one inquiry together: that record's team sees both, so the
-- pair isn't a cross-case connection (PER-5's duplicate warning covers it).
CREATE FUNCTION mcm.people_share_record(p_a uuid, p_b uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (SELECT 1 FROM mcm.case_participant x JOIN mcm.case_participant y ON y.case_id = x.case_id
                    WHERE x.person_id = p_a AND y.person_id = p_b)
        OR EXISTS (SELECT 1 FROM mcm.inquiry i
                     LEFT JOIN mcm.inquiry_help_request h ON h.inquiry_id = i.id
                    WHERE (i.caller_person_id = p_a AND h.subject_person_id = p_b)
                       OR (i.caller_person_id = p_b AND h.subject_person_id = p_a))
$$;

-- LINK-2: the people who are likely the same as p_person, with what matched. Deterministic SQL:
-- another record sharing at least one identifier (phone, email, address, social account, plate,
-- date of birth, or a birth year within one of an approximate one), whose name or other name is
-- similar (0.6 or more), or somewhat similar (0.45 or more) when a strong identifier (phone,
-- email, plate, date of birth) matches.
CREATE FUNCTION mcm.match_people(p_person uuid)
RETURNS TABLE (other uuid, name_similarity real, matched_on text[], score real)
LANGUAGE sql STABLE
SET search_path = pg_catalog
-- The name comparisons make the planner reach for JIT compilation, which costs far more than the query.
SET jit = off
AS $$
    WITH me AS (
        SELECT p.id, p.birth_date, coalesce(extract(year FROM p.birth_date)::int, p.birth_year) AS year, p.birth_year, p.family_name
          FROM mcm.person p WHERE p.id = p_person AND p.merged_into IS NULL
    ), ids AS (
        SELECT c2.person_id AS other, c1.kind AS what
          FROM mcm.contact_method c1
          JOIN mcm.contact_method c2 ON c2.kind = c1.kind AND c2.match_value = c1.match_value AND c2.person_id <> c1.person_id
         WHERE c1.person_id = p_person AND c1.kind IN ('phone', 'email', 'address', 'social')
           AND coalesce(c1.match_value, '') <> '' AND (c1.kind <> 'phone' OR length(c1.match_value) >= 7)
        UNION
        SELECT v2.person_id, 'plate'
          FROM mcm.person_vehicle v1
          JOIN mcm.person_vehicle v2 ON v2.plate_match = v1.plate_match AND v2.person_id <> v1.person_id
         WHERE v1.person_id = p_person AND v1.plate_match IS NOT NULL
        UNION
        SELECT o.id, 'date_of_birth'
          FROM me JOIN mcm.person o ON o.birth_date = me.birth_date AND o.id <> me.id
        UNION
        -- An approximate age on either side: birth years within one.
        SELECT o.id, 'age'
          FROM me JOIN mcm.person o ON o.id <> me.id
         WHERE (me.birth_year IS NOT NULL OR o.birth_year IS NOT NULL)
           AND abs(coalesce(extract(year FROM o.birth_date)::int, o.birth_year) - me.year) <= 1
           -- A weak identifier: only worth comparing all names for when the family names are close.
           AND public.similarity(mcm.search_text(o.family_name), mcm.search_text(me.family_name)) >= 0.4
    ), scored AS (
        SELECT i.other,
               (SELECT max(mcm.name_similarity(a, b)) FROM mcm.person_names(p_person) a, mcm.person_names(i.other) b) AS sim,
               array_agg(DISTINCT i.what ORDER BY i.what) AS what
          FROM ids i
          JOIN mcm.person o ON o.id = i.other AND o.merged_into IS NULL
         GROUP BY i.other
    )
    SELECT s.other, s.sim, s.what,
           (s.sim + 0.5 * cardinality(ARRAY(SELECT unnest(s.what) INTERSECT SELECT unnest(ARRAY['phone', 'email', 'plate', 'date_of_birth'])))
                  + 0.25 * cardinality(ARRAY(SELECT unnest(s.what) EXCEPT SELECT unnest(ARRAY['phone', 'email', 'plate', 'date_of_birth']))))::real
      FROM scored s
     WHERE s.sim >= 0.6
        OR (s.sim >= 0.45 AND s.what && ARRAY['phone', 'email', 'plate', 'date_of_birth'])
$$;

-- Records the matches for one person and alerts Directors to each new or reopened pair. Pairs
-- whose two people are already on a case together are left out: that case's team sees both, and
-- the duplicate warning (PER-5) covers it. Returns the number of pairs raised.
CREATE FUNCTION mcm.check_person_matches(p_person uuid)
RETURNS integer
LANGUAGE plpgsql
SET search_path = pg_catalog
-- The name comparisons make the planner reach for JIT compilation, which costs far more than the query.
SET jit = off
AS $$
DECLARE
    r       record;
    v_id    uuid;
    v_raise boolean;
    v_count integer := 0;
BEGIN
    -- In a fixed order, so two checks lock shared pairs in the same order.
    FOR r IN SELECT * FROM mcm.match_people(p_person) ORDER BY other LOOP
        CONTINUE WHEN mcm.people_share_record(p_person, r.other);
        v_raise := false;
        v_id := NULL;
        SELECT m.id INTO v_id
          FROM mcm.match_candidate m
         WHERE m.person_a = least(p_person, r.other) AND m.person_b = greatest(p_person, r.other);
        IF v_id IS NULL THEN
            -- Another transaction may be adding the same pair: whoever inserts it raises it.
            INSERT INTO mcm.match_candidate (person_a, person_b, score, name_similarity, matched_on)
            VALUES (least(p_person, r.other), greatest(p_person, r.other), r.score, r.name_similarity, r.matched_on)
            ON CONFLICT (person_a, person_b) DO NOTHING
            RETURNING id INTO v_id;
            v_raise := v_id IS NOT NULL;
        ELSE
            -- Something new matched: keep it, and a "not the same person" pair opens again (LINK-3).
            -- Only then is the row touched (and locked), so a person's every save doesn't fill the
            -- change log or wait on other checks.
            UPDATE mcm.match_candidate
               SET score = r.score, name_similarity = r.name_similarity, last_found_at = now(),
                   matched_on = ARRAY(SELECT DISTINCT x FROM unnest(matched_on || r.matched_on) x ORDER BY x),
                   status = CASE WHEN status = 'not_same' THEN 'open' ELSE status END,
                   decided_by = CASE WHEN status = 'not_same' THEN NULL ELSE decided_by END,
                   decided_at = CASE WHEN status = 'not_same' THEN NULL ELSE decided_at END
             WHERE id = v_id AND NOT (r.matched_on <@ matched_on)
            RETURNING old.status = 'not_same' INTO v_raise;
            v_raise := coalesce(v_raise, false);
        END IF;
        IF v_raise THEN
            v_count := v_count + 1;
            -- LINK-2, LINK-6: to Directors only, never to one who is either person.
            INSERT INTO mcm.alert (user_id, kind, record_type, record_id)
            SELECT u.id, 'possible_match', 'match_candidate', v_id
              FROM mcm.app_user u
              JOIN mcm.app_user_role ur ON ur.user_id = u.id AND ur.role = 'director'
             WHERE u.status = 'active' AND u.person_id IS DISTINCT FROM p_person AND u.person_id IS DISTINCT FROM r.other;
        END IF;
    END LOOP;
    RETURN v_count;
END
$$;

-- Once two people of an open pair are on one case or inquiry together, the pair is that record's
-- team's to see: it leaves the review, and the Directors' alerts about it are marked read.
CREATE FUNCTION mcm.settle_shared_pairs(p_person uuid)
RETURNS void
LANGUAGE sql
SET search_path = pg_catalog
AS $$
    UPDATE mcm.alert a SET read_at = now()
     WHERE a.kind = 'possible_match' AND a.read_at IS NULL
       AND a.record_id IN (SELECT m.id FROM mcm.match_candidate m
                            WHERE m.status = 'open' AND p_person IN (m.person_a, m.person_b)
                              AND mcm.people_share_record(m.person_a, m.person_b))
$$;

-- Every person who isn't merged away, in one transaction (the app's nightly run instead checks one
-- person per transaction). Returns the pairs raised.
CREATE FUNCTION mcm.check_all_matches()
RETURNS integer
LANGUAGE plpgsql
SET search_path = pg_catalog
-- The name comparisons make the planner reach for JIT compilation, which costs far more than the query.
SET jit = off
AS $$
DECLARE
    v_person uuid;
    v_count  integer := 0;
BEGIN
    FOR v_person IN SELECT id FROM mcm.person WHERE merged_into IS NULL ORDER BY id LOOP
        v_count := v_count + mcm.check_person_matches(v_person);
    END LOOP;
    RETURN v_count;
END
$$;

-- LINK-2: whenever a person's identifiers change or they are added to a case or inquiry, the
-- check runs in the same transaction, so the Directors' alert is immediate.
CREATE FUNCTION mcm.match_check_trigger()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF TG_TABLE_NAME = 'person' THEN
        PERFORM mcm.check_person_matches(NEW.id);
    ELSIF TG_TABLE_NAME = 'inquiry' THEN
        IF NEW.caller_person_id IS NOT NULL THEN
            PERFORM mcm.check_person_matches(NEW.caller_person_id);
            PERFORM mcm.settle_shared_pairs(NEW.caller_person_id);
        END IF;
    ELSIF TG_TABLE_NAME = 'inquiry_help_request' THEN
        IF NEW.subject_person_id IS NOT NULL THEN
            PERFORM mcm.check_person_matches(NEW.subject_person_id);
            PERFORM mcm.settle_shared_pairs(NEW.subject_person_id);
        END IF;
    ELSIF TG_TABLE_NAME = 'case_participant' THEN
        PERFORM mcm.check_person_matches(NEW.person_id);
        PERFORM mcm.settle_shared_pairs(NEW.person_id);
    ELSE
        PERFORM mcm.check_person_matches(NEW.person_id);
    END IF;
    RETURN NULL;
END
$$;

CREATE TRIGGER person_match_check
    AFTER INSERT OR UPDATE OF given_name, family_name, birth_date, birth_year ON mcm.person
    FOR EACH ROW EXECUTE FUNCTION mcm.match_check_trigger();
CREATE TRIGGER person_alias_match_check
    AFTER INSERT OR UPDATE OF name ON mcm.person_alias
    FOR EACH ROW EXECUTE FUNCTION mcm.match_check_trigger();
CREATE TRIGGER contact_method_match_check
    AFTER INSERT OR UPDATE OF kind, value ON mcm.contact_method
    FOR EACH ROW EXECUTE FUNCTION mcm.match_check_trigger();
CREATE TRIGGER person_vehicle_match_check
    AFTER INSERT OR UPDATE OF plate ON mcm.person_vehicle
    FOR EACH ROW EXECUTE FUNCTION mcm.match_check_trigger();
CREATE TRIGGER case_participant_match_check
    AFTER INSERT ON mcm.case_participant
    FOR EACH ROW EXECUTE FUNCTION mcm.match_check_trigger();
CREATE TRIGGER inquiry_match_check
    AFTER INSERT OR UPDATE OF caller_person_id ON mcm.inquiry
    FOR EACH ROW EXECUTE FUNCTION mcm.match_check_trigger();
CREATE TRIGGER inquiry_help_request_match_check
    AFTER INSERT OR UPDATE OF subject_person_id ON mcm.inquiry_help_request
    FOR EACH ROW EXECUTE FUNCTION mcm.match_check_trigger();
