-- HIST-3: the statistics and tag reports can leave out what came from MCM's paper files: an event
-- on a back-entered case or inquiry dated before the record was entered (its paper past). Work
-- recorded on it in the app afterwards is live work and is still counted.
CREATE FUNCTION mcm.from_paper(p_case uuid, p_inquiry uuid, p_on date)
RETURNS boolean
LANGUAGE sql
STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce((SELECT c.back_entered AND p_on < (c.created_at AT TIME ZONE 'America/Chicago')::date
                       FROM mcm.case_file c WHERE c.id = p_case), false)
        OR coalesce((SELECT i.back_entered AND p_on < (i.created_at AT TIME ZONE 'America/Chicago')::date
                       FROM mcm.inquiry i WHERE i.id = p_inquiry), false)
$$;
