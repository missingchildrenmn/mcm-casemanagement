-- Stage 11a: the do-not-disclose flag (PER-8). data-model.md "person".

-- The person's location and contact details must not be shared (for example an estranged adult who
-- doesn't want to be found), with the reason. The flag is shown wherever the person is shown, to
-- everyone who sees them, since whoever sees their contact details must know not to pass them on;
-- the reason is client data. The reason goes with the flag.
ALTER TABLE mcm.person
    ADD COLUMN do_not_disclose boolean NOT NULL DEFAULT false,
    ADD COLUMN do_not_disclose_reason text CHECK (char_length(do_not_disclose_reason) <= 2000),
    ADD CONSTRAINT person_do_not_disclose_reason CHECK (do_not_disclose OR do_not_disclose_reason IS NULL);

-- Whether p_user is shown the flag on p_person: everyone who may see the person, a team member
-- included (their directory contacts are shown to everyone). The reason isn't part of it.
CREATE FUNCTION mcm.shows_do_not_disclose(p_user uuid, p_person uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (SELECT 1 FROM mcm.person p WHERE p.id = p_person AND p.do_not_disclose)
       AND mcm.can_see_person(p_user, p_person)
$$;

-- PER-6: a merge keeps the protection. When the merged record was flagged, the kept one is too,
-- with both reasons (run as the merge begins, before merge_people updates the kept record's
-- other fields, which leaves these alone).
CREATE FUNCTION mcm.person_merge_do_not_disclose()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
DECLARE
    v_reason text;
BEGIN
    IF NEW.do_not_disclose THEN
        v_reason := mcm.merge_text((SELECT k.do_not_disclose_reason FROM mcm.person k WHERE k.id = NEW.merged_into),
                                   NEW.do_not_disclose_reason);
        IF char_length(v_reason) > 2000 THEN
            RAISE EXCEPTION 'Both records'' do-not-disclose reasons together are too long: shorten one first.' USING ERRCODE = 'MM001';
        END IF;
        UPDATE mcm.person k SET do_not_disclose = true, do_not_disclose_reason = v_reason WHERE k.id = NEW.merged_into;
    END IF;
    RETURN NULL;
END
$$;
CREATE TRIGGER person_merge_do_not_disclose
    AFTER UPDATE OF merged_into ON mcm.person
    FOR EACH ROW
    WHEN (OLD.merged_into IS NULL AND NEW.merged_into IS NOT NULL)
    EXECUTE FUNCTION mcm.person_merge_do_not_disclose();
