-- Stage 10b: the value of an hour of volunteer time (VOL-6), for grant applications. Empty when
-- MCM doesn't use it; otherwise dollars, such as 33.49. The Administrator sets it (ADM-1).
INSERT INTO mcm.setting (name, value) VALUES ('volunteer_hour_value', '')
ON CONFLICT (name) DO NOTHING;
