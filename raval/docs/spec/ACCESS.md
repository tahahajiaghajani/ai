# Access model (engineers)

Combines SharePoint (securables, inheritance, permission levels, item-level permissions, security trimming) with
Project Web App (global permissions, allow/deny with deny winning, security templates = permission levels) and
adds ABAC conditions, item-level row filters, validity windows and separation of duties.

## Objects
- `iam.securables(id, type, parent_id, acl_id, inherits, workspace_id, owner_id, title, sensitivity)`. The
  system root `00000000-0000-0000-0000-000000000001` (type `system`) holds global permissions and is the top of
  every chain. Workspaces are children of the root; forms, processes, libraries, reports and dashboards are
  children of their workspace; folders/documents/records/instances get a securable **only when** they need unique
  permissions (otherwise the item row's `securable_id` is null and it inherits from its container).
- `acl_id` = the securable whose assignments apply (itself when `inherits = false`). `Securables.BreakInheritance`
  (copy or not) / `RestoreInheritance` re-point the inheriting subtree in one statement.
- `iam.role_assignments`: principal (`user | group | org_unit | role | everyone`), permission level, `effect`
  allow/deny, `scope_unit_id` (roles only: the role's holders in that unit), `include_descendants` (org units:
  subtree; roles with a scope unit: also holders in units under it; ignored otherwise),
  `condition` (ABAC over `user.*`/`env.*`, e.g. office hours, `user.attributes.grade >= 5` or
  `{"field":"env.ip","op":"inCidr","value":["10.20.0.0/16"]}` — one network grammar, `Core/Security/Networks.cs`,
  for this operator, SQL's `core.cond_inet` and the browser's `lib/conditions.ts`), `row_filter`
  (condition over item fields, e.g. `{"field":"branch","op":"eq","ref":"user.attributes.branch"}`),
  `valid_from/valid_to`, `granted_by`, `reason`.
- Permission levels: named bit sets (`Perm`), built-in ones in `BuiltinLevels` (object: full control, design,
  edit, approve, contribute, read, submit, view only, monitor; global: system admin, security admin, auditor,
  AI admin, operator, help desk, workspace creator, member). Custom levels via `/api/permission-levels`.

## Decisions
- Principals of a person: user id, groups (direct, nested via `group_groups`, dynamic rules), org unit + its
  ancestors, business roles per unit (`iam.user_roles`). Cached 60 s, `InvalidatePrincipals` on membership changes.
- **Business roles in a unit** («رئیس شعبه» of the Fars region and its branches): a role grant with a scope unit
  matches holdings in that unit (with `include_descendants` also in units under it); a grant without one matches every
  holding. A holding without a unit (`user_roles.org_unit_id` null) is the role with no unit: it matches only grants
  without a scope unit, never one scoped to a unit (`AccessService.HoldingInScope`; `PrincipalDirectory.UsersOf`, which
  reviews, reports and «who holds» read, agrees). «Check permissions» says «این سمت را در واحد این دسترسی ندارد» when
  the person holds the role elsewhere. Process task routing is a separate rule: there a holding without a unit is a
  candidate for the role in every unit (`ProcessEngine.RoleMatch`, `ActorScope.GlobalRoles`).
- Effective = OR(allow levels of matching assignments on the ACL) AND NOT OR(deny levels). Global bits count only on
  the root. System administrators get everything unless `SecuritySettings.SeparationOfDuties` — then only
  management bits (`Perms.AdminManagement`), never business data.
- Items: `AccessService.Rows(who, container, Perm.ViewItems)` → `All`, or the list of row filters to OR together
  (compile each with `ConditionSql`); plus items with their own securable: `AclIdsWith(who, perm)` → the item is
  visible when `securables.acl_id ∈ set`. Combine: `(item.securable_id is null and (<all> or <row filters>)) or
  exists(select 1 from iam.securables s where s.id = item.securable_id and s.acl_id = any(@acls))`. Participants
  of a process case (initiator, assignees, candidates, CC) see it through the process module's own rule.
- Documents under versioning or content approval: the row filters of the rights used on the version a person reads
  (view, export, version history) read that version — its status, size, file type and last change — in lists, search
  and single documents alike; those of the rights that change the document (edit, delete, approve, delete versions)
  read the document itself, a newer draft or pending version included (`DocAccess.OnVersionRead`).
- Drafts and pending versions (`ReadScope.DraftSql`): readers read the last published version; the current draft or
  pending version is read by whoever may change or approve the document (an edit or approve right, its row filters
  reading the document itself as when they act on it) and by its author. **A person decides only on a version they
  read:** publishing, approving and rejecting need the current version to be the one they read and reviewed
  (`versionId`: 403 when they read only the published version, 409 when a newer one was saved meanwhile); deleting an
  old version needs one they may open (their version history shows it: drafts and rejected versions only to people who
  read drafts, 404 otherwise). The rights codes the document page reads (`DocAccess.Codes`) are decided as the server
  decides each action: the item rights (view, edit, delete, approve, export, version history, delete versions) with
  their row filters, «manage_lists» on the library (it lets a person discard someone else's lock). Every row of a
  document list carries its document's codes the same way (the version-read rights over the version that row shows),
  so the library's row menu offers per document what the document page offers, never the library's codes. Under the
  four-eyes rule (`SecuritySettings.MakerChecker`) the author of the pending version keeps «approve» (it also lets them
  discard a lock) but does not decide on that version: the page and the row carry `makerChecker` (the server's
  message) instead of offering «تأیید»/«رد».
- **Sharing** (SharePoint «Share»): a holder of «share» (`ShareItems`, in «ویرایش» and «طراحی») on an item (record,
  document, folder, case) who does not manage its permissions shares it — allow only, a level within their own rights,
  never with themselves, and with a group they are in (also by a dynamic rule), a unit they are in, a business role they
  hold or «همه» only a level the item's ACL gives them for good (unconditional allows without a row filter or an end,
  started, naming them, everyone, their unit, or a group or role they hold without an end and not by a dynamic rule):
  a share carries none of the sharer's ends or conditions, so it must not keep their own access past them —
  under the sharing policy (`SharingSettings`, section «sharing», Security → policy, `ISharingPolicy`): sharing on or
  off, only members of a group, never «همه» unless allowed, groups, units and roles of at most `MaxGroupSize` people
  (0: people only), a default end (`DefaultDays`) and a latest one (`MaxDays`), and classifications never shared
  (`BlockedSensitivities`, default secret). An item is as sensitive as the most sensitive of itself and its containers
  (`Sensitivity.Effective`); whoever manages a securable classifies it (`PUT /api/securables/{id}/sensitivity`, audited
  `permissions.sensitivity_changed`). Shares are marked `role_assignments.shared` and audited `permissions.shared`; the
  sharer sees only their own shares on the item's panel and in «اشتراک‌های من» (`GET /api/sharing/mine`) and takes them
  back (`permissions.share_revoked`), also once they lost «share». Whoever manages the item is not bound by the policy.
- **Access requests** (SharePoint «Request access», `AccessRequestService`, `/api/access-requests`): every refusal of
  a right on a securable names it — `AccessService.Refusal(securableId, message)`, thrown by `Demand`, `DemandGlobal`
  and `DemandAny` (the system root) and by the modules' own checks (`DocAccess.Demand`, `ProcessDefinitions.Visible`,
  `Saved.ReportFor/DashboardFor`, `RecordSecurity.DemandCreate`) — as problem+json `extra.securableId`, and the web's
  refusal pages (`AccessDenied`: administration pages on the root, the form fill page, item pages answered 403) and
  item menus (`requestAccessItem`/`RequestAccessButton`, for people who do not manage the item's permissions) open
  `/access/request?securable=`. Items the person may not read still answer 404 (nothing reveals them); the request
  page shows a title only to someone who may browse it. The people who manage the securable's permissions decide (a
  lower level, an end date, on the item or where its permissions are defined), never the requester. Identity settings:
  `AccessRequestsManagerFirst` — the requester's manager (their own, else the manager of their unit or the nearest
  unit above, as process routing finds it) confirms first (status `manager`, audited `access_request.endorsed`; the
  manager reads the item's title only when they may browse it; the item's managers are asked after it, and a decision
  of theirs before it is refused 409 `awaiting_manager`); `AccessRequestExpiryDays` (default 30, 0 = never) — an open
  request nobody decided in time is no longer offered, a late decision is refused 409 `expired`, and the daily
  `identity.housekeeping` marks it `expired`, tells the requester and audits `access_request.expired`.
- **Separation of duties** (`SodService`, `/api/admin/sod`, page «دسترسی‌ها ← تفکیک وظایف»): a static rule keeps two
  sides apart for one person — two roles or groups (a role held at any unit; a group with its nested and dynamic
  memberships), or two permission levels held on one securable and what is under it (migration 0508:
  `sod_rules.securable_id`). A level is held where the grants of one ACL read on that securable or under it — its own,
  or that of an item, list or folder under it with permissions of its own: a rule on the payments list holds on each
  payment shared on its own too — give the person every right in it (allows minus denies that always apply and always
  reach them — not through a membership or a role holding that ends, nor a dynamic rule that may let them go at some
  moment —, at the moment; global rights only on the system root's ACL), so a level that includes another holds both
  (full control holds every level rule's two sides; the form warns about such a pair); a system administrator's bypass
  of the ACL is not a grant. A rule `block`s (409
  `sod_conflict` naming the person, audited `sod.blocked` after the rollback) or `warn`s (`sod.warning`). Every change
  that can give someone a side compares what the people it concerns hold before and after it, inside its transaction
  (`SodService.Guard` + `SodCheck.Before`/`Include`, serialised per person with advisory locks): group members added
  or renewed, a group nested in another, a dynamic group's rule, a profile change (unit, title, manager, attributes)
  and a new or imported user (dynamic groups, unit and role grants), a unit moved in the org chart, a role held or
  renewed, a grant, a revoke (taking back a deny), broken or restored inheritance on an ACL read on a level rule's
  securable or under it, a document or folder moved — or restored where its folder no longer is — with what has
  permissions of its own in it, which then hangs under (and, while it inherits, reads) its new parent's ACL
  (`IAclChangeGuard`, run by `Securables`; `Securables.Reparenting` for moves; before it every ACL change — a grant or
  share, an approved access request, one taken back, inheritance broken or restored, a classification — is put to the
  modules' `IAclChangeRule`s, whether the person may make it now: the process module's `CaseAclRule` refuses a person an
  open step of a case is about, for the case and its records, with 403 `step_subject` (`StepSubject`, MODULES.md §2),
  and code that writes an ACL itself — a case's own securable made on first use — checks the same first), and what takes something away, since a deny it carried may have withheld a
  level and a dynamic group may read it: a membership or a role holding removed or ended (also by a group's owner), a
  group taken out of another, a group or a role deleted, an access review's removals (completing it by hand is
  refused; a review that applies itself leaves the lines behind the conflict unapplied, noted, and applies the rest).
  A change that must not be refused reports instead (`SodService.Reporting`: `sod.violation_found` in its
  transaction, naming the change, and recorded as a finding of the watch): the directory's sync, at sign-in and in the
  scheduled run — accounts it creates, profiles, units and managers it changes (`directory.user_synced`,
  `directory.managers_synced`), memberships of directory and mapped groups (`directory.memberships_synced`,
  `directory.group_members_synced`), nesting (`directory.group_nesting_synced`) and groups gone from the directory
  (`directory.groups_removed`); a change about more than 500 people takes everyone's lock instead of one per person
  (the server's lock table). The `identity.sod_watch` job (every 15 minutes) tells what was reported and finds what no
  check saw (a level's rights edited, a date passing, rows written directly): it records findings (`iam.sod_findings`,
  `sod.violation_found` / `sod.violation_resolved`) and tells the security administrators once per new violation
  (notification `sod.violation`, again when an exception for it ends). Rules are edited in place (`PUT /rules/{id}`,
  `sod.rule_changed` with `[{field, before, after}]`); other sides make another rule, so its exceptions in force are
  revoked. A violation is accepted as an exception for a documented reason until a date at most a year away — the end
  of a Tehran day at most `MaxExceptionDays` (366) days after today, the last day the form offers —
  (`POST /exceptions`, never one's own; `sod.exception_created`, revoked by `DELETE /exceptions/{id}`,
  `sod.exception_revoked`): while in force the violation shows as accepted and changes that make it pass
  (`sod.excepted`). Violations are computed in one pass over everyone and every rule (`GET /violations`, with since
  when the watch saw each and the exception in force). Rules and violations need security administration or the
  audit log to read, security administration to change.
- **Security trimming everywhere:** list endpoints, counts, search, RAG retrieval (inside the SQL), reports
  (dataset row security), notifications and links never reveal items a person cannot read.
- **AI over documents** needs, besides reading the document, «استفاده از هوش مصنوعی» (`UseAi`) and a library whose AI
  is open to the person: its switch on (off for a new library), neither confidential nor secret, and the person not
  among its AI exclusions — decided in the same SQL (`DocAccess.Scope(forAi)`, `DocAccess.AiRefusal`). Nothing else
  gives a model what such a library holds: it is embedded only while its switch is on, and its passages go to no
  reranker (its search is full text and trigrams) and its rows to no report narrative for those it is not open to. The switch,
  the classification and the exclusions are changed by holders of `ManagePermissions` on the library; the library's
  classification is written to `sensitivity` of its securables (docs/spec/MODULES.md §4).
- "Check permissions": `GET /api/securables/{id}/effective?userId=` explains every assignment (matched / why not).
- Every grant, revoke, inheritance change and level change is audited.
- **Entitlement files for auditors** (`EntitlementExport`, Excel): everything a user, group, unit or role can access
  (`GET /api/admin/access/principal/export`), the oversharing report (`…/access/oversharing/export`, one sheet per
  finding), items with permissions of their own (`…/access/unique/export`), separation-of-duties violations
  (`…/sod/violations/export`) and access review decisions (`…/access-reviews/export?id=|status=`). They need what the
  reports need (security administration or the audit log), show Persian names, end with a «مشخصات» sheet (report,
  organisation, Tehran time, who made it, filters) and are audited (`access_report.exported`, `sod.exported`,
  `access_review.exported`).
- **Settings changes** (security policy, directory, sharing, identity, AI and every other section the administration
  pages save) are audited field by field in the transaction of the save — `settings.changed` with the values before
  and after, a secret (`[Secret]`) only as changed — and kept as versions (`core.settings_history`, no secrets) that
  the settings page compares with the section as it is now and restores (`settings.restored`). Reading or restoring a
  section's history needs the right that saves it; a restore passes the section's save guards (the directory's rights
  checks) and validation like a save, and leaves secrets as they are.
- **Audit log integrity:** `AuditSealer` chains every event to the one before it. With the server's master key the
  chain is keyed — an HMAC-SHA256 under a key derived from `security.masterKey` (`AuditKey`), never stored in the
  database — so someone who can write to the database cannot recompute it. Events sealed before the key keep their
  unkeyed hash, pinned by a signed switch point (`core.audit_anchors`, audited `audit.keyed`); retention checkpoints
  are signed. The chain's head is signed every night (job `admin.audit_head`) and kept as a file in
  `<data>\audit\heads`; whoever may read the audit log downloads it (`GET /api/admin/audit/chain/head`, audited
  `audit.head_exported`) to keep away from the server and later checks the database against it (page «رویدادنگار»,
  `POST …/chain/head/verify`; `raval audit-head` and `raval audit-verify --head FILE` on the server). Verification
  reports a changed or rewritten event, events removed from the middle or the end, an unsigned or forged checkpoint,
  a log restored from an older copy and the table's guard turned off. The application's database account cannot
  change or delete audit events (triggers from migration 0507) except the sealer sealing a new event and the archive
  removing events a signed checkpoint covers; a restore sets the heads kept before it aside
  (`audit.heads_set_aside`).
