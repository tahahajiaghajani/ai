-- Shares (SharePoint «Share»): grants that a holder of «share» gave on an item without managing its permissions
-- (Securables.AddAssignment under the sharing policy, settings section «sharing»). Whoever shared takes their shares
-- back (Securables.RemoveAssignment) and lists them («اشتراک‌های من», GET /api/sharing/mine).
alter table iam.role_assignments add column if not exists shared boolean not null default false;
create index if not exists role_assignments_shared_idx on iam.role_assignments (granted_by) where shared;
