-- Access requests: an optional first step at the requester's manager and the expiry of requests nobody decided.
-- status: manager (waiting for the requester's manager) | pending (waiting for the item's managers) | approved |
-- rejected | cancelled | expired. A request is stale IdentitySettings.AccessRequestExpiryDays after it was made, or
-- after the manager confirmed it (endorsed_at).
alter table iam.access_requests add column if not exists manager_id uuid references iam.users(id) on delete set null;
alter table iam.access_requests add column if not exists endorsed_by uuid;
alter table iam.access_requests add column if not exists endorsed_at timestamptz;
alter table iam.access_requests add column if not exists endorse_note text;
create index if not exists access_requests_manager_idx on iam.access_requests (manager_id) where status = 'manager';
create index if not exists access_requests_open_idx on iam.access_requests ((coalesce(endorsed_at, created_at))) where status in ('manager', 'pending');
