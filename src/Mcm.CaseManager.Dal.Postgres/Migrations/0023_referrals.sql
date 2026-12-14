-- Stage 9a (third part): referrals (REF-1) and their follow-up tasks (REF-2). data-model.md
-- "referral". A referral belongs to a case or an inquiry and is seen and changed with it.

CREATE TABLE mcm.referral (
    id                 uuid PRIMARY KEY DEFAULT uuidv7(),
    case_id            uuid REFERENCES mcm.case_file (id),
    inquiry_id         uuid REFERENCES mcm.inquiry (id),
    organization_id    uuid NOT NULL REFERENCES mcm.organization (id),
    -- The professional spoken to at the organization, if known (PRO-1, PRO-2).
    contact_person_id  uuid REFERENCES mcm.person (id),
    referred_on        date NOT NULL,
    reason             text,
    status             text NOT NULL DEFAULT 'sent' CHECK (status IN ('sent', 'accepted', 'declined', 'completed')),
    outcome            text,
    recorded_by        uuid REFERENCES mcm.app_user (id),
    created_at         timestamptz NOT NULL,
    created_by         uuid,
    updated_at         timestamptz NOT NULL,
    updated_by         uuid,
    CHECK (num_nonnulls(case_id, inquiry_id) = 1)
);
CREATE INDEX referral_case_idx ON mcm.referral (case_id) WHERE case_id IS NOT NULL;
CREATE INDEX referral_inquiry_idx ON mcm.referral (inquiry_id) WHERE inquiry_id IS NOT NULL;
CREATE INDEX referral_organization_idx ON mcm.referral (organization_id);
CREATE INDEX referral_contact_idx ON mcm.referral (contact_person_id) WHERE contact_person_id IS NOT NULL;
SELECT mcm.enable_standard_triggers('mcm.referral');
-- Kept like activities: a mistake is corrected, not deleted.
REVOKE DELETE ON mcm.referral FROM mcm_app;

-- Every status change (data-model.md "Conventions").
CREATE TABLE mcm.referral_status_history (
    id           uuid PRIMARY KEY DEFAULT uuidv7(),
    referral_id  uuid NOT NULL REFERENCES mcm.referral (id),
    from_status  text,
    to_status    text NOT NULL,
    note         text,
    changed_at   timestamptz NOT NULL DEFAULT now(),
    changed_by   uuid REFERENCES mcm.app_user (id),
    created_at   timestamptz NOT NULL,
    created_by   uuid,
    updated_at   timestamptz NOT NULL,
    updated_by   uuid
);
CREATE INDEX referral_status_history_referral_idx ON mcm.referral_status_history (referral_id);
SELECT mcm.enable_standard_triggers('mcm.referral_status_history');
REVOKE DELETE, UPDATE ON mcm.referral_status_history FROM mcm_app;

-- A follow-up task on a referral (REF-2) also names the referral's case or inquiry, so it is
-- seen with it like every task on a record.
ALTER TABLE mcm.task ADD COLUMN referral_id uuid REFERENCES mcm.referral (id);
ALTER TABLE mcm.task ADD CONSTRAINT task_referral_parent_check
    CHECK (referral_id IS NULL OR case_id IS NOT NULL OR inquiry_id IS NOT NULL);
CREATE INDEX task_referral_idx ON mcm.task (referral_id) WHERE referral_id IS NOT NULL;

-- The task's record is the referral's.
CREATE FUNCTION mcm.task_check_referral()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.referral_id IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM mcm.referral r
         WHERE r.id = NEW.referral_id
           AND r.case_id IS NOT DISTINCT FROM NEW.case_id
           AND r.inquiry_id IS NOT DISTINCT FROM NEW.inquiry_id) THEN
        RAISE EXCEPTION 'A referral''s follow-up task belongs to the referral''s case or inquiry.'
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER task_check_referral
    BEFORE INSERT OR UPDATE OF referral_id, case_id, inquiry_id ON mcm.task
    FOR EACH ROW EXECUTE FUNCTION mcm.task_check_referral();

CREATE FUNCTION mcm.can_see_referral(p_user uuid, p_referral uuid)
RETURNS boolean
LANGUAGE sql
STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1 FROM mcm.referral r
         WHERE r.id = p_referral
           AND CASE WHEN r.case_id IS NOT NULL THEN mcm.can_see_case(p_user, r.case_id)
                    ELSE mcm.can_see_inquiry(p_user, r.inquiry_id) END)
$$;

CREATE FUNCTION mcm.can_edit_referral(p_user uuid, p_referral uuid)
RETURNS boolean
LANGUAGE sql
STABLE
SET search_path = pg_catalog
AS $$
    SELECT EXISTS (
        SELECT 1 FROM mcm.referral r
         WHERE r.id = p_referral
           AND CASE WHEN r.case_id IS NOT NULL THEN mcm.can_edit_case(p_user, r.case_id)
                    ELSE mcm.can_edit_inquiry(p_user, r.inquiry_id) END)
$$;
