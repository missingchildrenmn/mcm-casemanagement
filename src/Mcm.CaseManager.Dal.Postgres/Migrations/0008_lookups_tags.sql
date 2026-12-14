-- Stage 5 (first part): lookup-list administration (ADM-1), case categories and the tag list
-- (CASE-17, CASE-22, CASE-24, CASE-25) with redundancy warnings (ADM-4).
-- data-model.md "Lookup lists" and "case_category and tag".

-- ---------------------------------------------------------------------------------------------
-- Case categories: a flat list with a definition shown when a user picks one (CASE-22).
-- The starting list is the usual kinds of missing-child case; the Administrator adjusts it.
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.case_category (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    name        text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    definition  text,
    sort_order  integer NOT NULL DEFAULT 100,
    retired     boolean NOT NULL DEFAULT false,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
SELECT mcm.enable_standard_triggers('mcm.case_category');

INSERT INTO mcm.case_category (name, definition, sort_order) VALUES
    ('Runaway', 'The child left on their own.', 1),
    ('Family abduction', 'Taken or kept by a family member in breach of custody.', 2),
    ('Non-family abduction', 'Taken by someone who is not family.', 3),
    ('Lost, injured or otherwise missing', 'Missing for a reason not listed above, or not yet known.', 4);

-- Lists that had no definition get one, so every list the Administrator edits looks alike.
ALTER TABLE mcm.inquiry_type ADD COLUMN definition text;
ALTER TABLE mcm.activity_type ADD COLUMN definition text;

-- ---------------------------------------------------------------------------------------------
-- Tags: a hierarchy at most three levels deep, each with a definition and search keywords
-- (CASE-25). Names are unique among siblings only; the same name elsewhere is allowed but
-- warned about (ADM-4).
-- ---------------------------------------------------------------------------------------------
CREATE TABLE mcm.tag (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    parent_id   uuid REFERENCES mcm.tag (id),
    -- " › " separates the levels of a tag's path, so it can't be part of a name.
    name        text NOT NULL CHECK (btrim(name) <> '' AND strpos(name, ' › ') = 0),
    definition  text,
    keywords    text[] NOT NULL DEFAULT '{}',
    sort_order  integer NOT NULL DEFAULT 100,
    retired     boolean NOT NULL DEFAULT false,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid,
    CHECK (parent_id IS DISTINCT FROM id)
);
CREATE UNIQUE INDEX tag_sibling_name_idx
    ON mcm.tag (coalesce(parent_id, '00000000-0000-0000-0000-000000000000'::uuid), lower(name));
CREATE INDEX tag_parent_idx ON mcm.tag (parent_id);
SELECT mcm.enable_standard_triggers('mcm.tag');

-- The tag's depth (1 for a top-level tag), and its path ("Vulnerable › Medical › ADHD").
CREATE FUNCTION mcm.tag_path(p_tag uuid)
RETURNS text
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    WITH RECURSIVE up AS (
        SELECT id, parent_id, name, 1 AS n FROM mcm.tag WHERE id = p_tag
        UNION ALL
        SELECT t.id, t.parent_id, t.name, up.n + 1 FROM mcm.tag t JOIN up ON t.id = up.parent_id WHERE up.n < 10
    )
    SELECT string_agg(name, ' › ' ORDER BY n DESC) FROM up;
$$;

-- How many levels a tag and its sub-tags span (1 for a tag with no sub-tags).
CREATE FUNCTION mcm.tag_height(p_tag uuid)
RETURNS integer
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    WITH RECURSIVE down AS (
        SELECT id, 1 AS n FROM mcm.tag WHERE id = p_tag
        UNION ALL
        SELECT t.id, down.n + 1 FROM mcm.tag t JOIN down ON t.parent_id = down.id WHERE down.n < 10
    )
    SELECT max(n) FROM down;
$$;

-- At most three levels, and a tag can't be moved under itself or one of its own sub-tags.
CREATE FUNCTION mcm.tag_check_hierarchy()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_depth integer := 1;
    v_cursor uuid := NEW.parent_id;
BEGIN
    WHILE v_cursor IS NOT NULL LOOP
        IF v_cursor = NEW.id THEN
            RAISE EXCEPTION 'A tag can''t be placed under itself or one of its own sub-tags.'
                USING ERRCODE = 'check_violation';
        END IF;
        v_depth := v_depth + 1;
        IF v_depth > 3 THEN
            EXIT;
        END IF;
        SELECT parent_id INTO v_cursor FROM mcm.tag WHERE id = v_cursor;
    END LOOP;
    IF v_depth + coalesce(mcm.tag_height(NEW.id), 1) - 1 > 3 THEN
        RAISE EXCEPTION 'Tags go at most three levels deep.' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER tag_check_hierarchy
    BEFORE INSERT OR UPDATE OF parent_id ON mcm.tag
    FOR EACH ROW EXECUTE FUNCTION mcm.tag_check_hierarchy();

-- ---------------------------------------------------------------------------------------------
-- Redundancy checks (ADM-4). Names are compared after lower-casing, removing accents, and
-- turning punctuation and runs of spaces into single spaces; near matches use pg_trgm similarity.
-- ---------------------------------------------------------------------------------------------
CREATE FUNCTION mcm.normalize_name(p_name text)
RETURNS text
LANGUAGE sql STABLE
SET search_path = pg_catalog, public
AS $$
    -- Punctuation and other spacing become one space, so "Self-harm" and "Self harm" match.
    SELECT btrim(regexp_replace(lower(unaccent(coalesce(p_name, ''))), '[^a-z0-9]+', ' ', 'g'));
$$;

-- A rough singular form of each word, so "Runaways" and "Runaway" are flagged as similar.
-- Only plain plurals are trimmed (not "-ss", "-us", "-is" or short words), and a match on
-- this form alone is reported as a similar name, never as the same name.
CREATE FUNCTION mcm.name_stem(p_name text)
RETURNS text
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT string_agg(CASE
               WHEN w ~ '[^aeiou]ies$' AND length(w) > 5 THEN regexp_replace(w, 'ies$', 'y')
               WHEN w ~ '[^su]s$' AND w !~ 'is$' AND length(w) > 4 THEN regexp_replace(w, 's$', '')
               ELSE w END, ' ' ORDER BY i)
      FROM unnest(string_to_array(mcm.normalize_name(p_name), ' ')) WITH ORDINALITY AS x(w, i);
$$;

-- Everything that looks like the proposed tag: same name, a near name, a name matching a
-- keyword (either way), a parent or sub-tag with the same name, or a retired tag of the same
-- name. p_tag is the tag being edited (left out of the comparison), null for a new tag.
CREATE FUNCTION mcm.tag_redundancy(p_tag uuid, p_parent uuid, p_name text, p_keywords text[])
RETURNS TABLE (kind text, tag_id uuid, path text, retired boolean)
LANGUAGE sql STABLE
SET search_path = pg_catalog, public
AS $$
    WITH me AS (
        SELECT mcm.normalize_name(p_name) AS n, mcm.name_stem(p_name) AS s,
               ARRAY(SELECT mcm.normalize_name(k) FROM unnest(coalesce(p_keywords, '{}')) k
                      WHERE mcm.normalize_name(k) <> '') AS kw
    ),
    others AS (
        SELECT t.id, t.parent_id, t.retired, mcm.normalize_name(t.name) AS n, mcm.name_stem(t.name) AS s,
               ARRAY(SELECT mcm.normalize_name(k) FROM unnest(t.keywords) k) AS kw
          FROM mcm.tag t
         WHERE t.id IS DISTINCT FROM p_tag
    ),
    found AS (
        SELECT CASE
                   WHEN o.id = p_parent THEN 'parent'
                   WHEN o.parent_id = p_tag THEN 'child'
                   WHEN o.retired THEN 'retired'
                   ELSE 'same_name' END AS kind, o.id
          FROM others o, me
         WHERE me.n <> '' AND o.n = me.n
        UNION
        SELECT 'similar_name', o.id
          FROM others o, me
         WHERE me.n <> '' AND o.n <> me.n AND (o.s = me.s OR public.similarity(o.n, me.n) >= 0.5)
        UNION
        SELECT 'name_is_keyword', o.id
          FROM others o, me
         WHERE me.n <> '' AND me.n = ANY (o.kw)
        UNION
        SELECT 'keyword_is_name', o.id
          FROM others o, me
         WHERE o.n = ANY (me.kw)
    )
    SELECT f.kind, f.id, mcm.tag_path(f.id), t.retired
      FROM found f JOIN mcm.tag t ON t.id = f.id
     ORDER BY CASE f.kind WHEN 'retired' THEN 0 WHEN 'same_name' THEN 1 WHEN 'parent' THEN 2 WHEN 'child' THEN 3
                          WHEN 'name_is_keyword' THEN 4 WHEN 'keyword_is_name' THEN 5 ELSE 6 END,
              mcm.tag_path(f.id);
$$;
