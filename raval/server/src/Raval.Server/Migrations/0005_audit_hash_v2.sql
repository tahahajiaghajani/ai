-- Audit chain, hash version 2: the sealer hashes every column of a row (actor name, workspace, IP and user agent
-- too), so editing any of them breaks verification. Rows sealed before keep version 1 (null) and still verify.
alter table core.audit_log add column if not exists hash_version smallint;
