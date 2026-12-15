-- HIST-1: a record entered from MCM's paper files is marked back-entered when it is saved, and
-- stays so: the mark says the dates and outcome came from paper, which a later edit can't undo.
-- Who entered it and when are the row's created_by and created_at.
CREATE FUNCTION mcm.keep_back_entered()
RETURNS trigger
LANGUAGE plpgsql
SET search_path = pg_catalog
AS $$
BEGIN
    IF NEW.back_entered IS DISTINCT FROM OLD.back_entered THEN
        RAISE EXCEPTION 'Whether a record was back-entered from paper can''t be changed.'
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END
$$;
CREATE TRIGGER case_keep_back_entered BEFORE UPDATE OF back_entered ON mcm.case_file
    FOR EACH ROW EXECUTE FUNCTION mcm.keep_back_entered();
CREATE TRIGGER inquiry_keep_back_entered BEFORE UPDATE OF back_entered ON mcm.inquiry
    FOR EACH ROW EXECUTE FUNCTION mcm.keep_back_entered();
