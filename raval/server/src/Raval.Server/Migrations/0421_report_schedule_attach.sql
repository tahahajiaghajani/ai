-- A scheduled delivery's choice to send its file with the email (module "reports", docs/spec/MODULES.md §5): off = the
-- email links to the file only. The administrator's policy (notify_delivery: emailAttachments, emailAttachmentMaxMb) may
-- still keep it behind the link.

alter table rpt.schedules add column if not exists attach boolean not null default false;
