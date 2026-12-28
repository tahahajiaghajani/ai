-- Named connections of service tasks (bpm 02xx): where an HTTP or SOAP task calls and with which credentials. Models
-- name a connection (raval:config connector.connection); the credentials themselves — passwords, tokens, secret header
-- values, secret values for {{secret.…}} placeholders and client certificates — are encrypted with the server's secret
-- protection (like [Secret] settings) and never leave the server. Each connection is a securable: integration
-- administrators manage connections, and a designer puts one in a model only with the design right on it. Idempotent.
create table if not exists bpm.connections (
  id              uuid primary key,
  securable_id    uuid not null references iam.securables(id),
  name            text not null,                       -- what models write: lower-case latin
  title           text not null,
  description     text,
  base_url        text not null,                       -- scheme, host, port and path prefix the credentials are sent to
  auth_type       text not null default 'none',        -- none | basic | bearer
  username        text,                                -- basic
  secrets         jsonb not null default '{}'::jsonb,  -- {password, token, headers:{name:v1…}, values:{name:v1…}, certificate, certificatePassword}
  certificate     jsonb,                               -- the client certificate as people see it: subject, issuer, thumbprint, notAfter
  server_thumbprint text,                              -- pinned SHA-256 of a server certificate no trusted authority issued
  fingerprint     text,                                -- inline credentials moved here by the one-time move (dedupe)
  created_by      uuid,
  created_at      timestamptz not null default now(),
  updated_by      uuid,
  updated_at      timestamptz not null default now(),
  deleted_at      timestamptz
);
create unique index if not exists connections_name_uq on bpm.connections (name) where deleted_at is null;
create unique index if not exists connections_fingerprint_uq on bpm.connections (fingerprint) where fingerprint is not null and deleted_at is null;
