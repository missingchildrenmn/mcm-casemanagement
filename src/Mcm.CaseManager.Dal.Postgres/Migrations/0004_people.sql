-- People: names and aliases, languages, contact methods with safe-contact instructions, fuzzy
-- search and duplicate checks (requirements PER-1 to PER-5, PER-10, PER-11; data-model.md
-- "People").
--
-- PER-10: there is deliberately no free-text "flag" or label column on a person. Descriptions
-- are factual notes; nothing here labels people.

-- Text as compared by search and duplicate checks: no accents, lower case, single spaces.
-- unaccent() isn't immutable (its dictionary could change), so this wrapper names the
-- dictionary explicitly and is declared immutable, which lets it be used in indexes.
CREATE FUNCTION mcm.search_text(p text)
RETURNS text
LANGUAGE sql IMMUTABLE PARALLEL SAFE
SET search_path = pg_catalog
AS $$
    SELECT btrim(regexp_replace(lower(public.unaccent('public.unaccent'::regdictionary, coalesce(p, ''))),
                                '\s+', ' ', 'g'))
$$;

-- Phone numbers compared by their digits only; a US number is compared without the leading 1.
CREATE FUNCTION mcm.phone_digits(p text)
RETURNS text
LANGUAGE sql IMMUTABLE PARALLEL SAFE
SET search_path = pg_catalog
AS $$
    SELECT CASE
               WHEN length(d) = 11 AND left(d, 1) = '1' THEN substr(d, 2)
               ELSE d
           END
      FROM (SELECT regexp_replace(coalesce(p, ''), '\D', '', 'g') AS d) AS x
$$;

-- Languages people speak (PER-11). An Administrator-maintained lookup list (stage 5 adds the
-- screen); values in use are retired, never deleted.
CREATE TABLE mcm.language (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    name        text NOT NULL UNIQUE CHECK (btrim(name) <> ''),
    sort_order  integer NOT NULL DEFAULT 100,
    retired     boolean NOT NULL DEFAULT false,
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
SELECT mcm.enable_standard_triggers('mcm.language');

-- A starting list: English and Spanish first, then languages commonly spoken in Minnesota.
INSERT INTO mcm.language (name, sort_order) VALUES
    ('English', 1),
    ('Spanish', 2),
    ('American Sign Language', 10),
    ('Amharic', 20),
    ('Arabic', 20),
    ('Chinese (Cantonese)', 20),
    ('Chinese (Mandarin)', 20),
    ('French', 20),
    ('Hmong', 20),
    ('Karen', 20),
    ('Khmer', 20),
    ('Lao', 20),
    ('Ojibwe', 20),
    ('Dakota', 20),
    ('Oromo', 20),
    ('Russian', 20),
    ('Somali', 20),
    ('Swahili', 20),
    ('Tigrinya', 20),
    ('Vietnamese', 20);

-- One record per person, whatever their roles (requirements section 3, PER-1).
-- Either a date of birth or an approximate birth year, never both.
CREATE TABLE mcm.person (
    id                  uuid PRIMARY KEY DEFAULT uuidv7(),
    given_name          text NOT NULL DEFAULT '',
    family_name         text NOT NULL DEFAULT '',
    birth_date          date,
    birth_year          integer CHECK (birth_year BETWEEN 1880 AND 2200),
    gender              text CHECK (gender IN ('female', 'male', 'another')),
    interpreter_needed  boolean NOT NULL DEFAULT false,
    notes               text,
    merged_into         uuid REFERENCES mcm.person (id),
    created_at          timestamptz NOT NULL,
    created_by          uuid,
    updated_at          timestamptz NOT NULL,
    updated_by          uuid,
    CHECK (btrim(given_name) <> '' OR btrim(family_name) <> ''),
    CHECK (birth_date IS NULL OR birth_year IS NULL)
);
-- No trigram indexes: at MCM's size (a few hundred people a year) search and duplicate checks
-- scan the table, which is fast. If that changes, add GIN trigram indexes on
-- mcm.search_text(...) and a trigram-operator prefilter to the queries in PersonDal.
SELECT mcm.enable_standard_triggers('mcm.person');

-- Other names: aliases, nicknames, former names (PER-1).
CREATE TABLE mcm.person_alias (
    id          uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id   uuid NOT NULL REFERENCES mcm.person (id),
    name        text NOT NULL CHECK (btrim(name) <> ''),
    kind        text NOT NULL DEFAULT 'alias' CHECK (kind IN ('alias', 'nickname', 'former', 'other')),
    created_at  timestamptz NOT NULL,
    created_by  uuid,
    updated_at  timestamptz NOT NULL,
    updated_by  uuid
);
CREATE INDEX person_alias_person_idx ON mcm.person_alias (person_id);

SELECT mcm.enable_standard_triggers('mcm.person_alias');

-- Languages a person speaks (PER-11, TEAM-2): at most one primary language; whether they can
-- interpret in it (used for team members).
CREATE TABLE mcm.person_language (
    id             uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id      uuid NOT NULL REFERENCES mcm.person (id),
    language_id    uuid NOT NULL REFERENCES mcm.language (id),
    is_primary     boolean NOT NULL DEFAULT false,
    can_interpret  boolean NOT NULL DEFAULT false,
    notes          text,
    created_at     timestamptz NOT NULL,
    created_by     uuid,
    updated_at     timestamptz NOT NULL,
    updated_by     uuid,
    UNIQUE (person_id, language_id)
);
CREATE UNIQUE INDEX person_language_one_primary_idx ON mcm.person_language (person_id) WHERE is_primary;
SELECT mcm.enable_standard_triggers('mcm.person_language');

-- Phones, emails, addresses (PER-2). `safety` says whether MCM may use it: 'safe', 'unsafe'
-- (never use it, for example a phone an abuser can see) or 'unknown' (not yet confirmed; ask
-- before using). `instructions` holds how to use it ("texts only", "no voicemail").
-- A number that is no longer in use stays on record (is_current = false), because it still
-- identifies a repeat caller.
CREATE TABLE mcm.contact_method (
    id            uuid PRIMARY KEY DEFAULT uuidv7(),
    person_id     uuid NOT NULL REFERENCES mcm.person (id),
    kind          text NOT NULL CHECK (kind IN ('phone', 'email', 'address', 'social', 'other')),
    value         text NOT NULL CHECK (btrim(value) <> ''),
    safety        text NOT NULL DEFAULT 'unknown' CHECK (safety IN ('safe', 'unsafe', 'unknown')),
    instructions  text,
    is_preferred  boolean NOT NULL DEFAULT false,
    is_current    boolean NOT NULL DEFAULT true,
    match_value   text GENERATED ALWAYS AS (
                      CASE kind
                          WHEN 'phone' THEN mcm.phone_digits(value)
                          ELSE mcm.search_text(value)
                      END) STORED,
    created_at    timestamptz NOT NULL,
    created_by    uuid,
    updated_at    timestamptz NOT NULL,
    updated_by    uuid
);
CREATE INDEX contact_method_person_idx ON mcm.contact_method (person_id);
CREATE INDEX contact_method_match_idx ON mcm.contact_method (kind, match_value);
SELECT mcm.enable_standard_triggers('mcm.contact_method');

-- The app user's own person record, so later stages can keep users out of their own file
-- (TEAM-11) and show team members in the directory.
ALTER TABLE mcm.app_user ADD COLUMN person_id uuid UNIQUE REFERENCES mcm.person (id);

-- Who may see and edit a person (requirements section 2, "Access to records"). For now: the
-- intake team, case workers and Directors, who search all people to recognize repeat callers.
-- Later stages narrow this here, in one place: protection of MCM's own people (TEAM-8 to
-- TEAM-12) and people linked only to cases the user can't see.
CREATE FUNCTION mcm.can_see_person(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT p_person IS NOT NULL AND mcm.user_has_role(p_user, 'intake')
$$;

CREATE FUNCTION mcm.can_edit_person(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.can_see_person(p_user, p_person)
$$;

-- How similar two names are, 0 to 1, ignoring accents, case, and word order. Used by search and
-- by the duplicate check.
CREATE FUNCTION mcm.name_similarity(p_a text, p_b text)
RETURNS real
LANGUAGE sql IMMUTABLE PARALLEL SAFE
SET search_path = pg_catalog
AS $$
    SELECT CASE
               WHEN mcm.search_text(p_a) = '' OR mcm.search_text(p_b) = '' THEN 0::real
               ELSE greatest(
                   public.similarity(mcm.search_text(p_a), mcm.search_text(p_b)),
                   public.similarity(
                       array_to_string(ARRAY(SELECT w FROM unnest(string_to_array(mcm.search_text(p_a), ' ')) AS w ORDER BY w), ' '),
                       array_to_string(ARRAY(SELECT w FROM unnest(string_to_array(mcm.search_text(p_b), ' ')) AS w ORDER BY w), ' ')))
           END
$$;
