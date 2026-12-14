-- Stage 10a: aggregate reports (RPT-1 to RPT-6). The reports are queries; this adds the smallest
-- count they show (RPT-5): a count from 1 up to one less than this is shown as "fewer than" it,
-- so a family can't be picked out. The Administrator changes it on the settings page.
INSERT INTO mcm.setting (name, value) VALUES ('report_min_count', '3')
ON CONFLICT (name) DO NOTHING;

-- Who may run the aggregate reports (RPT-3): Directors and Reporters.
CREATE FUNCTION mcm.can_run_reports(p_user uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT mcm.user_has_role(p_user, 'director') OR mcm.user_has_role(p_user, 'reporter')
$$;

-- RPT-1: a case subject's age group for counting, as mcm.subject_is_adult works it out (CASE-18),
-- but null when it can't be told (no date or year of birth and no group set by hand), so an
-- unknown age is counted as unknown rather than as a minor.
CREATE FUNCTION mcm.subject_age_group(p_case uuid, p_person uuid)
RETURNS text
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT CASE
               WHEN p.birth_date IS NOT NULL THEN CASE WHEN extract(year FROM age(x.on_date, p.birth_date)) >= 18 THEN 'adult' ELSE 'minor' END
               WHEN p.birth_year IS NOT NULL AND extract(year FROM x.on_date) - p.birth_year <> 18
                   THEN CASE WHEN extract(year FROM x.on_date) - p.birth_year > 18 THEN 'adult' ELSE 'minor' END
               ELSE cp.age_group
           END
      FROM mcm.case_participant cp
      JOIN mcm.person p ON p.id = cp.person_id
      JOIN mcm.case_file c ON c.id = cp.case_id
     CROSS JOIN LATERAL (SELECT coalesce(c.missing_since, (c.opened_at AT TIME ZONE 'America/Chicago')::date) AS on_date) x
     WHERE cp.case_id = p_case AND cp.person_id = p_person AND cp.role = 'subject'
     LIMIT 1
$$;
