-- Stage 5: indexes for the History view and the access reports (AUD-6, AUD-9), so they don't
-- read the whole audit log as it grows. No new tables, so no triggers.

-- "Which entries mention this record": the access log's record id list.
CREATE INDEX access_log_record_ids_idx ON audit.access_log USING gin (record_ids);

-- "Which rows were made under this record": a child row's insert entry names its parent.
CREATE INDEX change_log_insert_person_idx ON audit.change_log (table_name, (new_values ->> 'person_id'))
    WHERE operation = 'insert';
CREATE INDEX change_log_insert_inquiry_idx ON audit.change_log (table_name, (new_values ->> 'inquiry_id'))
    WHERE operation = 'insert';
CREATE INDEX change_log_insert_document_idx ON audit.change_log (table_name, (new_values ->> 'document_id'))
    WHERE operation = 'insert';
