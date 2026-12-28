-- Two-step codes are accepted once (RFC 6238 §5.2): the time step of the last code a person used. A code is taken only
-- when its step is later; a new authenticator secret (enrolment, reset, switch-off) starts over.
alter table iam.users add column if not exists mfa_last_step bigint;
