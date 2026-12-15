-- HIST-3: reports can leave out what was entered from MCM's paper files: back-entered cases and
-- inquiries, and what belongs to them (intakes, activities, referrals, tasks).
CREATE FUNCTION mcm.is_back_entered(p_case uuid, p_inquiry uuid)
RETURNS boolean
LANGUAGE sql
STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce((SELECT c.back_entered FROM mcm.case_file c WHERE c.id = p_case), false)
        OR coalesce((SELECT i.back_entered FROM mcm.inquiry i WHERE i.id = p_inquiry), false)
$$;
