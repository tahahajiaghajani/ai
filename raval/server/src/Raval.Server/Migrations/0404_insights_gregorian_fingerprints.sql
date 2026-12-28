-- An anomaly insight's fingerprint ends with its day, yyyyMMdd (InsightsJob.AnomalyFingerprint: the day of the anomaly the
-- row holds in data->>'day'). raval.exe formatted it with the process culture until it pinned the invariant one
-- (ProcessCulture): a server whose account was set to Persian (fa-IR) wrote the Persian calendar's day
-- (anomaly:…:14050912), the new version the Gregorian one (anomaly:…:20261203). InsightStore.Save replaces only the rows
-- with the same fingerprint, so after the upgrade each open anomaly insight would be inserted a second time and both would
-- show until valid_until (seven days). The day is rewritten from data->>'day' (JSON's ISO date, which no culture changes),
-- as the job writes it now; a row already written so, or one without its day, is left as it is.
update rpt.insights
   set fingerprint = regexp_replace(fingerprint, ':[^:]*$', ':' || translate(left(data->>'day', 10), '-', ''))
 where kind = 'anomaly'
   and data->>'day' ~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}'
   and fingerprint ~ ':[^:]*$'
   and fingerprint <> regexp_replace(fingerprint, ':[^:]*$', ':' || translate(left(data->>'day', 10), '-', ''));
