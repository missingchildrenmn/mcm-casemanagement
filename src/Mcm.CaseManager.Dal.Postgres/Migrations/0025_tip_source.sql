-- Stage 9c (second part): source-protected tips (TIP-2). data-model.md "Access to tips".

-- Who sees the caller of an inquiry (their name, phone and linked person record). Anyone who
-- sees the inquiry, unless it is a source-protected tip: then Directors; the intake team (and so
-- every case worker) during the intake window; after it, case workers with edit access to one of
-- its cases, or every case worker while it has no case.
CREATE FUNCTION mcm.can_see_tip_source(p_user uuid, p_inquiry uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.can_see_inquiry(p_user, p_inquiry)
       AND (NOT EXISTS (SELECT 1 FROM mcm.inquiry i
                          JOIN mcm.inquiry_type t ON t.id = i.type_id
                          JOIN mcm.inquiry_tip tp ON tp.inquiry_id = i.id
                         WHERE i.id = p_inquiry AND t.code = 'tip' AND tp.source_protected)
            OR mcm.user_has_role(p_user, 'director')
            OR (mcm.user_has_role(p_user, 'intake') AND mcm.tip_in_window(p_inquiry))
            OR (mcm.user_has_role(p_user, 'case_worker')
                AND (NOT EXISTS (SELECT 1 FROM mcm.tip_case tc WHERE tc.inquiry_id = p_inquiry)
                     OR EXISTS (SELECT 1 FROM mcm.tip_case tc
                                 WHERE tc.inquiry_id = p_inquiry AND mcm.can_edit_case(p_user, tc.case_id)))))
$$;
