-- Demo accounts (docs/spec/DEMO.md §3): the people a demo package brings. Only the demo seeder marks an account; while
-- the «demo» settings section is on, the sign-in page lists them for a one-click sign-in and the header switches
-- between them. No API sets the mark, so a real account can never be signed into without its password.
alter table iam.users add column if not exists demo boolean not null default false;
create index if not exists users_demo_idx on iam.users (display_name, id) where demo and deleted_at is null;
