-- Validating the signature on a consent form (PER-9, CASE-28, CASE-32), and restrictions on media
-- use (PER-9). data-model.md "consent".
--
-- MCM's consent form is notarized, or its signature is validated with a selfie of the signer
-- holding their government ID. Until someone at MCM has checked that, the form doesn't count,
-- for a minor's form as for an adult's.

ALTER TABLE mcm.consent
    ADD COLUMN validation_method         text CHECK (validation_method IN ('notary', 'selfie_id')),
    -- From the form's notary block.
    ADD COLUMN notarized_on              date,
    ADD COLUMN notary_name               text,
    ADD COLUMN notary_title              text,
    ADD COLUMN notary_state              text,
    ADD COLUMN notary_county             text,
    ADD COLUMN notary_commission_expires date,
    -- The form allows media use of the person's name, image and story unless restricted in writing.
    ADD COLUMN media_restrictions        text,
    ADD CONSTRAINT consent_notary_details CHECK (
        CASE WHEN validation_method = 'notary'
             THEN notarized_on IS NOT NULL AND btrim(coalesce(notary_state, '')) <> ''
             ELSE num_nonnulls(notarized_on, notary_name, notary_title, notary_state, notary_county, notary_commission_expires) = 0
        END),
    ADD CONSTRAINT consent_notary_dates CHECK (
        notarized_on >= signed_on AND notary_commission_expires >= notarized_on);

-- Whether a consent form counts (CASE-28): not withdrawn, its person still a subject of the case,
-- its signature validated and the form checked by someone at MCM (CASE-32); and for an adult
-- subject (CASE-20) signed under a legal authority (not as a parent), with at least one document
-- attached and checked as an adult's form.
CREATE OR REPLACE FUNCTION mcm.consent_is_current(p_consent uuid)
RETURNS boolean
LANGUAGE sql STABLE
SET search_path = pg_catalog
AS $$
    SELECT coalesce((
        SELECT k.withdrawn_at IS NULL
               AND k.validation_method IS NOT NULL
               AND k.verified_by IS NOT NULL
               AND EXISTS (SELECT 1 FROM mcm.case_participant cp
                            WHERE cp.case_id = k.case_id AND cp.person_id = k.subject_person_id AND cp.role = 'subject')
               AND (NOT mcm.subject_is_adult(k.case_id, k.subject_person_id)
                    OR (k.authority <> 'parent' AND k.verified_as_adult
                        AND EXISTS (SELECT 1 FROM mcm.document_link l WHERE l.team_kind = 'consent' AND l.team_record_id = k.id)))
          FROM mcm.consent k WHERE k.id = p_consent), false)
$$;
