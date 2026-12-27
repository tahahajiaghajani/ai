# Demo package, full export/import and a fresher look («بستهٔ نمایشی»)

The owner wants to present Raval from start to end, with realistic processes, without preparing anything by hand:

- install the latest version;
- **import one file** (as a backup is restored);
- sign in as different people (switching in one click) and take each process from its first step to its end.

The app must also **export all its data** to one file just as easily, and import such a file.

Last, two small rounds of polish:

- **UX:** permissions decide who may start, see and fill a process or a form (that is how work is «assigned»). They are
  hidden under the «…» menu today and must be easy to find everywhere.
- **UI:** better colours and buttons, done centrally and cheaply.

## 1. Parts and owners

| Part | Owner | Branch |
|---|---|---|
| §2 one-file export and import (restore from the browser), CLI `export`, packages in `restore` | A | `raval/demo-io` |
| §4 seeder core, people and organisation, HR workspace, scenario tests | B1 | `raval/demo-seed` |
| §3 demo mode and quick sign-in / user switching | B2 | `raval/demo-mode` |
| §4.5 project-management workspace (from B1's branch) | C | `raval/demo-seed-pmo` |
| §4.6 EDMS workspace (from B1's branch) | D | `raval/demo-seed-edms` |
| §5 UI/UX refresh | E | `raval/ui-refresh` |
| §6 CLI `demo-package`, merging, the guide, CI | M | `raval/demo-trial` |

The shared contracts are already committed with this file:

- migration `0545_identity_demo_accounts.sql` (`iam.users.demo`);
- `Modules/Identity/DemoSettings.cs` (settings section `demo`);
- `Modules/Demo/DemoSeeder.cs`, holding the signatures the CLI calls.

Do not change their shape; add to them.

## 2. One-file export and import (A)

### 2.1 The package (`.ravbak`)

A zip archive that holds:

| Entry | Contents |
|---|---|
| `manifest.json` | See below. |
| `database.dump` | `pg_dump -Fc` of the whole database, made online and consistent, as the backup service makes it. |
| `blobs/<the store's own relative paths>` | Every file of the attachment store that the database refers to. The store is content-addressed, so these are names of hex digests and the folders they sit in. |

The manifest is `{format: 1, app: "raval", kind: "export" | "demo" | "backup", version, createdAt, jalali, keyId,
database, pgVersion, dump: {file, bytes, sha256}, blobs: {count, bytes}, counts: {users, workspaces, forms, processes,
cases, records, documents}, organization}`.

- `kind` is `export` when an operator asks for it in the browser or with `raval export`, and `demo` when
  `raval demo-package` writes it (§6).
- `keyId` is `MasterKeyEscrow.KeyIdOf` of the server that wrote the package.
- `organization` is the name in the branding settings, if any.

`BackupPackage` (namespace `Raval.Modules.Admin`, owned by A) is the one place that reads and writes packages. Both the
browser and the CLIs use it:

```csharp
public static class BackupPackage {
  public const string Extension = ".ravbak";
  // dumps `database` of options' PostgreSQL server as the application's account, packs the files of `blobsDir` the
  // database refers to, writes the manifest; streams (never the whole dump in memory); returns the manifest.
  public static Task<PackageManifest> Write(RavalOptions options, string database, string blobsDir, string outFile,
      string kind, CancellationToken ct);
  // opens and checks a package without extracting it (structure, manifest, sizes, names); throws ApiException.BadRequest
  // with a Persian message for a file that is not a Raval package or is damaged.
  public static PackageManifest Inspect(string file);
}
```

### 2.2 Export

On the Operations page, «پشتیبان‌گیری» tab, the button «خروجی کامل» queues a job (kind `admin.export`, lane system,
owner = the person, `Admit`). The job:

- writes `raval-export-<jalali>-<time>.ravbak` into the backups folder;
- records a `core.backups` row of kind `export`.

When it is done:

- the row offers «دریافت»: `GET /api/admin/backups/{id}/download`, streamed with range support,
  `.RequireRateLimiting(HeavyWork.Files)`, audited `backup.downloaded` by what the response sends, not by the Range
  header asked: the whole file or a part from its first byte always, a part after it only when the same person has no
  download of the file from the same address within a day (the rest of a download resumed); nothing for 304, 412, 416;
- the person who asked is notified.

Rights:

- export and download need ManageBackups **and** being a system administrator (`Administrators.Is`), because the
  file holds every record;
- the existing pruning keeps the newest export and removes older ones by `KeepDays`: the export before a new one goes
  with it once past its days (a backup keeps the last earlier good dump beside its own, but a package holds everything,
  and two of them would leave the next export no room).

`raval export [--out FILE] [--force] [--data-dir DIR] [--pg-bin DIR]` does the same from the command line, with the
same room rule (exit 2 and nothing written when the estimate says the package would leave under 2 GB free on its
folder's disk, unless `--force`, which passes over the estimate and never over the watch below; `raval backup` has the
rule too, for its dump and the attachment files it copies). The dump is taken as the
newest one written — a backup's, an export's, `raval backup`'s or `raval export`'s, recorded with the tables' data as it
began (`core.dump_sizes`) — scaled by how much the tables have grown since, never less: a dump of an installation's
first week does not stand for it two years later, after its nightly backups were switched off. Before any (an install
upgraded from a version without the measures), the newest good nightly or manual backup of the last week stands for it;
without one either, it is a third of the tables' data (the tables of embeddings whole). Since that is an estimate, the export, the backups, `raval
export` and `raval backup` — forced or not — also watch the disk while they write and stop before it falls under 2 GB,
taking away what they wrote (`RoomWatch`); `raval backup --force --no-blobs` records its dump, so one run of the dump
alone corrects an estimate that refused one (the folder it prints is not pruned: delete it unless it is kept). The
safety dump `raval setup` takes before an upgrade's migrations is refused before it is written only on a measured size
(a dump recorded or a backup of the last week) or a disk under 2 GB already: the third of the tables' data would hold
the upgrade — the installer's exit code 10, its services stopped — on a disk the dump fits, and no `--force` is there
to pass over it; the watch stops it as it does every other.

### 2.3 Import (restore from a file)

Import is the restore of a backup, from the browser. Same tab, button «بازگردانی از فایل».

1. **Upload.** `POST /api/admin/backups/import` streams the file to disk at `<data>/restore/incoming/<id>.ravbak`.
   - It is never buffered in memory.
   - The limit is the setting `backup.maxImportGb` (default 50).
   - It needs ManageBackups and a system administrator.
   - The response is `BackupPackage.Inspect` plus the key situation (`sameKey` or `otherKey`) and the version check.
     A package of a **newer** version is refused: «ابتدا نسخهٔ … را نصب کنید».
   - So is a package written by a **newer PostgreSQL** (its manifest's `pgVersion`) than this server's database
     (`server_version_num`) or its `pg_restore` (db.pgBinDir's, else PATH's): `pg_dump` writes an archive format an
     older `pg_restore` does not read («unsupported version (1.16) in file header»), so such a package could never be
     restored here. It is refused at the upload (400 `newer_postgres`, «این بسته با PostgreSQL ۱۷ ساخته شده و پایگاه
     دادهٔ این سرور PostgreSQL ۱۶ است؛ ابتدا PostgreSQL ۱۷ یا تازه‌تر را نصب کنید …») — a package of its own major
     version or an older one is taken —, again when its restore is applied, and by `raval restore` before the service
     is stopped (`PgVersions`). A backup's dump names no PostgreSQL: `pg_restore`'s refusal of its header is said in
     Persian, with the version of the `pg_restore` that refused it.
2. **Confirm.** `POST /api/admin/backups/import/{id}/restore` takes:
   - `{confirm: "بازگردانی"}`;
   - re-authentication (`AuthModule.Reauthenticate`: password, or the second factor's code when the person has one);
   - optional key escrow: the file's text and its passphrase.

   The server then:
   - writes `<data>/restore/pending.json` with the file, who asked (id, username, name), when, and the key plan from
     `RestoreKeys.Decide`;
   - audits `backup.restore_requested` in the current database;
   - answers 202;
   - stops with `HardwareTierService.RestartExitCode` (3011) after the response is flushed.

   Under the Windows service, the recovery actions start it again, as the hardware tier relies on. Elsewhere the answer
   says the server must be started again.
3. **Apply.** At start, before migrations, `StagedRestore.ApplyPending(options, log)` runs. It is called from
   `ServerHost`'s start path; tests call it directly.
   1. Restore into a **new** database `<db>__restore`:
      - the superuser of raval.json creates the database (owner = the application's role) and its extensions (the
        install's list);
      - `pg_restore` runs **as the application's role**, never the superuser, with `--no-owner --no-acl --role=<app>`;
        a role that reaches past its database — a superuser, a member of a superuser role or of
        `pg_execute_server_program`, `pg_write_server_files` or `pg_read_server_files`, CREATEROLE before PostgreSQL 16
        (`RestoreToc.Powers`) — refuses the restore before anything is unpacked, and the confirmation already answers
        409 `restore_account` (`StagedRestore.AccountProblem`), since the dump's functions, views and checks run as it;
      - it uses a TOC list (`pg_restore -l`, filtered, `-L`) that keeps only allowed entry types in Raval's schemas and
        drops `EXTENSION`, `EVENT TRIGGER`, `FOREIGN DATA WRAPPER`, `SERVER`, `USER MAPPING`, `PUBLICATION`,
        `SUBSCRIPTION`, `PROCEDURAL LANGUAGE`, and functions in languages other than sql/plpgsql. Anything unexpected
        refuses the restore;
      - before it, schema `public` (where the extensions are; by default the database owner's, so the application's
        role's) becomes the superuser's and nobody else may create in it, for good: an operator, function or type the
        dump's code put there would be found by any session that keeps the default search_path, the superuser's too;
      - after it, no superuser session opens the database: the catalog is checked (`RestoreToc.CatalogProblems`) as the
        application's role on a connection that searches only `pg_catalog`, every name cast to text — once after
        `pg_restore` and once more after the migrations and the clean-up of step 3, which fire the dump's triggers. It
        refuses what reaches past the database, a schema not Raval's, any operator, operator class or family, cast,
        collation, conversion, text search object or transform (Raval makes none), and anything in `public` but the
        extensions'.

      A crafted dump must not run code as the superuser.
   2. On success:
      - rename the live database to `<db>__before_restore_<stamp>`, dropping an older one of that name pattern first;
      - rename `<db>__restore` to `<db>`.

      Both renames run in one transaction, and `applying.json` records phase `swapping` with the name the live database
      goes under (`before`) before they run. A start that finds phase `swapping` (the server stopped while they
      committed, or the call failed) asks the catalog: the database before under that name means they committed, and
      the restore is finished; otherwise it is given up as below. When PostgreSQL does not answer, `applying.json` is
      kept for the next start.

      On failure: drop `<db>__restore`, keep the live database, and record the error for the page.
   3. Then, against the restored database:
      - run this version's migrations and `Seeder.Run`;
      - copy the package's missing blobs into the store, with each name checked (no `..`, no rooted paths, hex names
        only);
      - set the kept chain heads aside, as `raval restore` does (`AuditService.SetHeadsAside`);
      - clear `iam.sessions`: everyone signs in again.
   4. **Other key** (`keyId` differs and no escrow was given):
      - the secrets stored in the database stay unreadable and must be entered again, as with `--keep-key`;
      - the package's audit rows cannot be verified here. They are moved to `core.audit_log_foreign` (migration `06xx`:
        the row as JSON, the source key id, and when it was imported), with the append-only guard disabled around the
        move, as migrations do;
      - `core.audit_log`, the anchors and the verifications are emptied, so the sealer starts a fresh keyed chain;
      - for kind `demo` the rows are dropped rather than kept.

      With an escrow, the key is adopted as `raval restore --key-file` does.
   5. Last:
      - audit `system.restored` in the new chain with the requester, file name, sha256, manifest summary, key plan,
        rows set aside and `unreadableSecrets` (whether it holds stored secrets the key in use cannot open, asked once
        the key is settled — also by a run finished at a later start, which prepared nothing; the log says it then too;
        also in the outcome, so the Operations page asks for them again only then, whatever the key plan — not after a
        demo, which holds none);
      - write the restore log to `<data>/logs/restore-<stamp>.log`;
      - move the package to `<data>/restore/done/`.

   The page meanwhile shows a full-screen «در حال بازگردانی…». It polls `/api/health` until the server answers, then
   goes to the sign-in page with a notice. A failed apply shows its error on the Operations page:
   `GET /api/admin/backups/restore/last`.
4. **CLI.** `raval restore FILE.ravbak` restores a package as step 3 does, never as the superuser: with the service
   stopped it copies the package among the uploads, writes the request (`RestorePerson.CommandLine`, audited without
   an actor) and runs `StagedRestore.ApplyPending` at once; the key plan comes from `--key-file` / `--keep-key` as
   for a backup folder. A refused package exits 1 and changes nothing; the copy is not kept. A backup (the folder of
   `raval backup` or setup's `pre-upgrade-<time>`, a nightly `.dump` with its `.json`) takes the same path: its request
   (`source: backup`) names the dump where it lies and the backup's `blobs` folder (none with `--no-blobs`), its
   manifest is read in place of a package's (a newer version refused, its dump's digest checked when the manifest
   names it), and its key is the manifest's — else, for a backup of an earlier version, the escrow's or that of its
   copy of raval.json; when none is known (`--keep-key`), the plan is `foreign`. The run writes into the command's
   log (`<data>/logs/restore.log`), and the backup stays where it is.
5. **First run.** On a system with no forms or processes of its own, the home page shows system administrators one card
   «شروع سریع». It links to the import, and to the demo package when one is downloaded.

Tests:

- package round trip: write, inspect, restore into another database;
- the TOC filter refuses an event trigger or a foreign server;
- zip slip and a size bomb are refused; so is a zip whose end record (or Zip64 record) declares more entries than the
  limit or than its length can hold, before .NET reads its central directory into memory;
- a newer version is refused; so is a package of a newer PostgreSQL, at the upload, and a dump of one in Persian;
- same key versus other key: the audit chain verifies after the restore, and the foreign rows are kept;
- rights: an administrator without ManageBackups is refused, and an API token is refused with `session_required`;
- the endpoints are in `ApiScopes` on purpose (scope admin).

### 2.4 Restore trust boundary

A restore (package or backup) replaces the whole database — settings, people, password hashes, rows, functions — so
whoever made the file is in effect an administrator of the application: the confirmation says so in Persian on the page
(`PackageRestore.tsx`) and in `raval restore` (`RestoreCommand.Trust`, also with `--yes`). What never follows from a
restored file, nor from anything an administrator sets in the browser: the server running a program, a file read or
written outside the data folder and its stores, a UNC path or anything sending the service's Windows credentials, a
file of the database's choosing for a native parser, a connection to this machine, link-local or metadata addresses
outside raval.json's allow-list. **Rule:** a database value never names a program, a folder outside the data folder or a
UNC path — those are raval.json's (`RavalOptions`); hosts called by function stay settings, behind the checks below.

| Sink | What feeds it | Rule | Proof |
| --- | --- | --- | --- |
| Process start: antivirus | raval.json `storage.antivirusCommand` | the key the settings once held is never read; health warns until saved | `FilesTests.TheAntivirusCommandComesFromRavalJsonNeverFromTheDatabase` |
| Process start: `pg_dump`/`pg_restore`, `llama-server`, `nvidia-smi`, CLI tools | raval.json (`db.pgBinDir`, `ai.llamaDir`), PATH | no path or command from the database; `ai.extraArgs` and a model's args pass an allow-list (`LlamaServerArgs`) | `LlamaArgsTests` |
| Files of attachment rows | `core.blobs.sha256`, `storage_path` | only `ab/cd/<sha>` under the store, in any Windows form (UNC, `\\?\`, devices, reserved names, trailing dots, streams, short names, case, separators, `..`, rooted); a symbolic link or junction in the store (file or folders) serves nothing | `FilesTests.AStoragePathInAnyWindowsFormNamesNoFileButTheStoresOwn`, `…ALinkInsideTheStoreServesNothing`, `…AFileRowNeverNamesAFileOutsideTheStore` |
| Backup folder; files of backup and export rows | raval.json `paths.backups`; `core.backups.file_name` | the folder is never a setting (an earlier `backup.path` is named by the health check until saved); a row names only a dump or export name in that folder (`BackupService.FileOf`), for list, download, delete and prune | `BackupFolderTests` (3 tests), `PackageRestoreTests.An_export_in_a_folder_written_relative_to_the_working_folder_is_served` |
| Attachment files a restore takes | a package (extracted and digest-checked by `BackupPackage`) or a backup's `blobs` folder read where it lies | `StagedRestore.CopyBlobs`: only a store path whose SHA-256 is its name, never through a link (file, folder or the folder itself) | `BackupRestoreTests.Only_files_named_by_their_content_are_taken_from_a_backup_and_never_through_a_link` |
| Model files (`llama-server`, a native GGUF parser) | `models.json` and the files in raval.json's models folder (installer, `raval model import`, folder copy, or an upload by a ManageAi administrator) | the database names no model file; a model's path stays inside the folder (`ModelRegistry.IsInside`); `Gguf.Read` (managed) checks an upload's header and metadata — the upload itself is an administrator's file for a native parser (open issue) | `ModelRegistryTests` (`Ai/RuntimeTests.cs`), `AiApiTests.ModelsImportUploadActivateRemove` |
| Other parsers | uploads and blobs | PDF text (PdfPig), Office (OpenXml, ClosedXML), images in prints (`PdfImage`, ours, bounded), fonts (only the bundled Vazirmatn into HarfBuzz) — all managed except HarfBuzz, which never gets a file of the database | `PdfImageTests.A_png_is_inflated_only_as_far_as_the_image_it_declares` |
| Client certificates of process connections | `bpm` connection rows (PKCS#12, encrypted) | read by .NET's `X509CertificateLoader` (its PKCS#12 limits) before the operating system imports the key — the one parser of the operating system fed bytes of the database, for mutual TLS by design; offered only to the connection's own host | `ConnectionTests.AClientCertificateGoesOnlyToItsConnectionsHost` |
| PostgreSQL as the superuser | the restored database | a restore runs `pg_restore`, migrations and checks as the application's account; the superuser opens only `postgres` and the fresh, empty `<db>__restore` (extensions, before `pg_restore`); `raval backup` and setup's safety dump run `pg_dump` as the superuser (no SQL of the database runs: `search_path` empty, `restrict_nonsystem_relation_kind` on 16.4+/17), setup's `Bootstrap` updates extensions with public the superuser's and checked | `BackupRestoreTests.A_backup_whose_code_waits_for_the_superuser_runs_nothing_as_it`, `PublicSchemaTests` |
| HTTP: process connections and connectors, webhooks, AI endpoints (direct and proxied), the SMS gateway | settings `process.connectorAllowedHosts`, rows of `bpm` connections, automation actions, `ai.providers`, `notifications.smsUrlTemplate` | `OutboundGuard` on every connection actually made (literal, name, DNS answer, redirect): never loopback, unspecified, this machine's own addresses (every unicast address of its interfaces, LAN and global, and their IPv4 subnets' broadcast and network addresses — read again when the network changes and at least every minute), link-local (metadata), multicast/broadcast, other clouds' metadata or the database's own port, unless raval.json `outbound.allowLocal` names the address (and port); through a proxy the target is checked by name; only http(s); no credentials of the service's account (no `UseDefaultCredentials`); connectors and webhooks follow no redirect themselves | `OutboundGuardTests` (7 tests; this machine's LAN address: `…This_machines_own_addresses_are_refused_like_loopback_unless_raval_json_names_them`, also for SMTP's socket and the directory's check) |
| SMTP (notifications, report deliveries, the email connector) | settings `notifications.smtpHost`/`smtpPort` | connected by `OutboundGuard.Connect`, MailKit handed the socket; credentials only the settings' own | `OutboundGuardTests.Smtp_and_the_directory_reach_no_local_address_unless_raval_json_names_it` |
| LDAP (sign-in, sync) | settings `directory.host`, `fallbackHosts` | every address of the host passes `OutboundGuard.Check` before the library connects; bind is Basic with the settings' account or anonymous — never Negotiate with the service's Windows credentials | same test |
| Restore confirmation | the person restoring | says in Persian that the file's accounts and passwords replace the server's, and to restore only a file from a trusted source | `PackageRestore.test.tsx`, `BackupRestoreTests.The_restore_prompt_says_that_the_files_accounts_replace_the_servers` |

A refusal is not silent. An email or SMS the guard refuses fails for good (its job ends without a retry) and is told:
the health page's check «اعلان‌ها (ایمیل و پیامک)» and the alerts `notify:email` / `notify:sms` (`DeliveryHealth`,
`AlertRules.Delivery`, ManageSystem, after 15 minutes) name a channel that is on and whose deliveries failed with none
going since — within a day and since a save changed one of that channel's settings (`DeliveryHealth.SettingsOf`) —,
quote the newest error and,
for a refused host, the outbound.allowLocal entries it needs (`OutboundGuard.EntryFor`: never one for the database's
port); what shows the channel works again resolves it: a delivery that goes — a notification's, or «ارسال اعلان
آزمایشی», which goes to the presser on every channel that is on whatever the templates and their preferences say, past
the quiet hours, and says which channel cannot reach them (`NotificationsModule.TestKind`) — or a direct test send that
goes (its audit event). The failures are counted up to a cap («بیش از ۱۰۰۰»), each read a short range of
`notification_deliveries_channel_idx` (migration 0509), never the day's failures sorted. An upgrade tells it before
anyone misses a notice: `raval setup` resolves the hosts the settings and rows name (SMTP, the SMS gateway, the domain
controllers, the enabled AI servers: `OutboundHosts`) and warns of each the guard refuses, with the entries that would
open it — it never writes them into raval.json (proof:
`HealthAlertTests.EmailsTheOutboundGuardRefusesAreToldWithTheEntryTheirHostNeeds`,
`HealthAlertTests.AnSmsChannelRepairedIsResolvedByTheTestNotificationADirectTestOrASaveOfItsSettings`,
`HealthAlertTests.ADayOfFailuresIsCountedUpToItsCapAndReadFromItsIndex`,
`OutboundGuardTests.The_entry_that_would_open_a_refused_address_is_named_but_never_for_the_database_port`,
`DevSetupTests.Setup_twice_then_status_backup_restore`).

Known limits: the directory library resolves a controller's name again after the guard's check (an answer that changes
in between is not caught); through a proxy the target is checked by name, and a name only the proxy resolves passes; a
ManageAi administrator's model upload reaches llama.cpp's GGUF parser after `Gguf.Read` checked its header and metadata,
not its tensor table; on an external PostgreSQL 16 older than 16.4, `raval backup`'s superuser `pg_dump` runs without
`restrict_nonsystem_relation_kind` (CVE-2024-7348).

## 3. Demo mode and quick sign-in (B2)

`DemoSettings` (section `demo`, ManageSecurity):

- `Enabled` (default false);
- `Notice`: an optional line shown in the banner.

`iam.users.demo` marks demo accounts. Only the seeder sets it; there is no API that sets it.

When demo mode is on:

- `GET /api/auth/demo` (anonymous) lists the active demo accounts with id, display name, title, unit, roles (names),
  a colour, and the workspace hints the seeder stores in `attributes.demoHint`, in the org chart's order: units as its
  tree shows them, in a unit its manager first and then by name, people without a unit last (so the CEO comes first).
  When the mode is off it answers 404.
- `POST /api/auth/demo/signin {userId}` (anonymous, CSRF header, rate-limited as the login is) signs in as that demo
  account.
  - It is the password sign-in without the password: the network policy, the status checks and `MfaPolicy.Demands` all
    apply.
  - It is audited `auth.demo_signin`.
  - It is refused when the mode is off (404) and for accounts that are not demo accounts (404).
- `POST /api/auth/demo/switch {userId}` works from a session only (an API token gets `session_required`). It ends the
  current session, starts one for the target and is audited `auth.demo_switch` (from, to).

On the page:

- The sign-in page gets a section «ورود سریع (نسخهٔ نمایشی)». Its cards, in two columns, list each person once in the
  server's order and show the name, title, unit and small tags of the workspaces the person shows up in; filter chips
  («همه» and each workspace hint) narrow them; one click signs in.
- The header gets a «تغییر کاربر» button with the current person's avatar. It opens a popover of the same list (each
  person once, with title, unit and workspace tags) with a search box and the same chips; one click switches. After a
  switch the page reloads to `/`, which drops the query cache and the live connection.
- A thin banner «نسخهٔ نمایشی» shows the notice (a notice that starts with the title does not repeat it).
- The health page shows a warning «حالت نمایشی روشن است».
- The users page shows a tag «نمایشی» on demo accounts.

Tests: off means 404; a non-demo target is refused; a disabled account is refused; a network rule applies; switch
needs a session; audits are written.

## 4. The demo content (B1, C, D)

### 4.1 Architecture

`Raval.Modules.Demo` is server code, so `raval demo-package` (§6) and the tests run the same seeder.

`DemoSeeder.Run(IServiceProvider root, DemoSeedOptions, ct)`:

- opens a scope;
- refuses when any `iam.users.demo` exists;
- builds the directory (§4.3) and settings (§4.2);
- runs every `IDemoWorkspace` found in the assembly by `Order`: first `Seed`, then `SeedCases` (§4.7).

A workspace class lives in its own file (`DemoHr.cs`, `DemoPmo.cs`, `DemoEdms.cs`), so the owners never edit the same
file. It works through the services as the person who would do it: `DemoContext.As("pm.hosseini")` gives a
`UserContext`. It uses the services, never SQL, except for what has no service (the `demo` flag, the first admin).

`DemoContext` (B1) offers:

- lookups: `User(username)`, `Unit(key)`, `Role(code)`, `Group(key)`, `Workspace(key)`;
- `CreateWorkspace`;
- `CreateForm(ws, key, title, schema, kind)`, which creates and publishes;
- `CreateProcess(ws, key, name, BpmnWriter.SimpleModel or xml, …)`, which creates, saves, lints (no errors allowed) and
  publishes;
- `Grant(securableId, principal, level)`;
- `AddRecord(username, formKey, data)`;
- `StartCase(username, processKey, data)`;
- `CompleteTask(username, caseId, taskName, outcome, data)`, which asserts the task is that person's;
- `UploadDocument(username, library, folder, fileName, bytes)`.

Each of these throws, with what failed, the moment anything is off.

Processes are built with `BpmnWriter` (`SimpleModel`, auto-layout) and its config: assignments, `form`, `fieldStates`,
`approval: true`, due dates, notifications. Field keys are lowerCamel and Latin; labels are Persian.

Forms are realistic, with 8–16 fields each:

- the right types: date (Jalali), currency with words, nationalCode, mobile, sheba sensitive, user, orgUnit, lookup, file;
- required fields, `visibleIf`, and calculations (days between dates, totals, tax, risk score and level);
- options with Latin values and Persian labels.

### 4.2 Settings the seeder sets

- `demo.Enabled = true`, with the notice «همهٔ نام‌ها و داده‌ها ساختگی‌اند.» (the banner prints «نسخهٔ نمایشی» before it).
- Branding organisation «بانک نمونه», when a branding section exists.
- No MFA requirement, no password expiry, no network rules.
- A session lifetime of at least 8 hours.
- Report results kept for at most 5 seconds (`reports.CacheSeconds`, `DemoSeeder.ReportCacheSeconds`; an installation keeps
  them a minute), so a case moved on in the presentation is in the dashboard's next run.

All demo accounts share the password `Raval-Demo-1405` (`DemoSeeder.DefaultPassword`). They are active, not required to
change it, and have `demo = true`.

### 4.3 The organisation (B1)

The root unit is renamed «بانک نمونه»; its manager is `ceo`.

| Unit key | Name | Parent | Manager |
|---|---|---|---|
| hr | معاونت سرمایهٔ انسانی و پشتیبانی | root | hr.deputy |
| hr-personnel | ادارهٔ امور کارکنان | hr | hr.head |
| hr-training | ادارهٔ آموزش و توسعه | hr | hr.training |
| it | معاونت فناوری اطلاعات | root | it.deputy |
| it-pmo | دفتر مدیریت پروژه‌ها | it | pmo.head |
| it-dev | ادارهٔ توسعهٔ نرم‌افزار | it | dev.head |
| it-infra | ادارهٔ زیرساخت و شبکه | it | infra.head |
| fin | معاونت مالی | root | fin.deputy |
| fin-acc | ادارهٔ حسابداری | fin | fin.acc |
| fin-treasury | ادارهٔ خزانه‌داری | fin | fin.treasury |
| sec | ادارهٔ دبیرخانه و اسناد | root | sec.head |
| legal | ادارهٔ حقوقی و قراردادها | root | legal.head |

People: username, name and title. Each sits in the unit they manage, or the unit given.

| Username | Name | Title |
|---|---|---|
| admin | مدیر سامانه | system administrator; root unit; takes part in no process |
| ceo | دکتر کامران رستگار | مدیرعامل |
| hr.deputy | مریم احمدی | معاون سرمایهٔ انسانی |
| hr.head | رضا کریمی | رئیس امور کارکنان |
| hr.expert | زهرا موسوی | کارشناس امور کارکنان (hr-personnel) |
| hr.training | سارا نوری | رئیس آموزش و توسعه |
| it.deputy | حمید صادقی | معاون فناوری اطلاعات |
| pmo.head | نرگس جعفری | رئیس دفتر مدیریت پروژه‌ها |
| pm.hosseini | امیر حسینی | مدیر پروژه (it-pmo) |
| pm.mohammadi | لیلا محمدی | مدیر پروژه (it-pmo) |
| dev.head | بهزاد کاظمی | رئیس توسعهٔ نرم‌افزار |
| dev.ghasemi | محمد قاسمی | کارشناس ارشد نرم‌افزار (it-dev) |
| infra.head | فاطمه رحیمی | رئیس زیرساخت و شبکه |
| fin.deputy | بهرام اکبری | معاون مالی |
| fin.acc | الهام شریفی | رئیس حسابداری |
| fin.treasury | جواد یزدانی | خزانه‌دار |
| sec.head | نیلوفر فرهادی | رئیس دبیرخانه و اسناد |
| sec.archive | کیوان فتحی | مسئول بایگانی (sec) |
| legal.head | شیرین صالحی | رئیس حقوقی و قراردادها |

Every name is fictional. Give each person an email `<username>@bank.example` and a mobile `0912…`.

Business roles (code: name → holders, each in their unit):

- `hr-expert`: کارشناس منابع انسانی → hr.expert
- `training-expert`: کارشناس آموزش → hr.training
- `project-manager`: مدیر پروژه → pm.hosseini, pm.mohammadi
- `pmo-manager`: مدیر دفتر پروژه‌ها → pmo.head
- `accountant`: کارشناس مالی → fin.acc
- `treasurer`: خزانه‌دار → fin.treasury
- `secretariat`: مسئول دبیرخانه → sec.head
- `archivist`: مسئول بایگانی → sec.archive
- `legal-expert`: کارشناس حقوقی → legal.head
- `it-support`: مسئول تجهیزات و دسترسی‌ها → infra.head

Groups (key: name → members):

- `managers`: مدیران → every unit manager and ceo
- `hr-team`: تیم سرمایهٔ انسانی → hr.deputy, hr.head, hr.expert, hr.training
- `recruitment-committee`: کمیتهٔ جذب → hr.deputy, hr.head, it.deputy
- `pmo-team`: تیم مدیریت پروژه → pmo.head, pm.hosseini, pm.mohammadi
- `ccb`: کمیتهٔ کنترل تغییرات → it.deputy, pmo.head, dev.head
- `risk-committee`: کمیتهٔ ریسک → it.deputy, pmo.head, fin.deputy, legal.head
- `finance-team`: تیم مالی → fin.deputy, fin.acc, fin.treasury
- `doc-reviewers`: بازبینان اسناد → legal.head, hr.head, dev.head
- `secretariat-team`: دبیرخانه → sec.head, sec.archive

`attributes.demoHint` holds the workspaces each person shows up in («منابع انسانی»، «مدیریت پروژه»، «اسناد»), for the
quick sign-in.

### 4.4 Workspace «منابع انسانی» (B1, key `hr`, colour green)

Permissions:

- everyone may start the leave request and the document requests and sees their own items;
- `hr-team` manages the workspace;
- `managers` read the leave records of their unit's subtree (level «خواندن» on the leave form with the row filter
  `$orgUnit inMyUnitTree`), so a manager's HR dashboard counts his people's leave and HR reads all of it;
- `managers` may start recruitment;
- `hr-expert` may start clearance.

Processes (`→` is the order; «تأیید» is an approval with approve/reject; a reject notifies the initiator and ends at
«رد شد»):

1. **`leave-request` «درخواست مرخصی»** (case form `leave-request`).
   - Fields: type (استحقاقی، استعلاجی، بدون حقوق، ساعتی); from/to dates; days (calculated); for hourly, a date and
     from/to time; substitute (user); reason; contact mobile; medical certificate (file, required for استعلاجی).
   - HR's fields, hidden before HR's step: registered in attendance (checkbox), remaining balance, HR note.
   - Steps: start → «تأیید مدیر مستقیم» (initiatorManager, due 1 business day) → if days > 3, «تأیید معاون»
     (managerChain level 2) → «ثبت در امور کارکنان» (role hr-expert, HR fields editable, due 2 business days) → notify
     the initiator → end «تأیید و ثبت شد».
2. **`recruitment` «درخواست جذب و استخدام نیرو»**.
   - Fields: job title, requesting unit (orgUnit, default the initiator's), headcount, contract type, minimum degree,
     fields of study, years of experience, duties, skills, proposed salary (currency), reason (replacement/expansion),
     needed by.
   - Steps: start (managers) → «بررسی کارشناسی منابع انسانی» (hr-expert: budget-line yes/no, opinion) → «تأیید معاون
     سرمایهٔ انسانی» (unitManager of `hr`, fixed) → if headcount > 2 or salary > ۸۰۰٬۰۰۰٬۰۰۰ ریال, «تأیید مدیرعامل»
     (unitManager root) → «غربالگری و معرفی نامزدها» (hr-expert: a grid of candidates with name, degree, years and
     score; resumes) → «مصاحبهٔ تخصصی» (the initiator, `sameAs` start: selected candidate, score, recommendation) →
     «صدور حکم و قرارداد» (hr-expert: start date, contract number) → notify → end.
3. **`clearance` «تسویه‌حساب کارکنان»**.
   - Fields: employee (user), unit (orgUnit), last working day, reason (استعفا/بازنشستگی/پایان قرارداد/انتقال),
     personnel number, notes.
   - Steps: start (hr-expert) → parallel split:
     - «تحویل کار و اموال» (unitManager, unitFrom variable = the unit field);
     - «تسویهٔ تجهیزات و دسترسی‌ها» (it-support: laptop returned, accounts disabled);
     - «تسویهٔ مالی» (accountant: loan balance and advance as currency, settled);
     - «تسویهٔ اسناد» (archivist: documents returned).

     Then join → «تأیید نهایی و صدور برگ تسویه» (unitManager of hr-personnel) → notify the participants → end.

### 4.5 Workspace «مدیریت پروژه» (C, key `pmo`, colour indigo)

Lists:

- `projects` «پروژه‌ها»: name, code, project manager (user), sponsor (user), unit, start, end, budget (currency),
  progress %, status. Status is a form workflow: پیشنهادی → در حال اجرا → متوقف ↔ در حال اجرا → بسته‌شده, with who
  allowed per transition.
  - Seed 5 projects with fictional bank projects:
    - «پیاده‌سازی بانکداری باز»;
    - «نوسازی سامانهٔ کارت»;
    - «مهاجرت مرکز داده»;
    - «احراز هویت دیجیتال (eKYC)»;
    - «همراه‌بانک نسخهٔ ۵».
- `contractors` «پیمانکاران»: name, national id, economic code, contact person, mobile, sheba (sensitive, mask last4),
  contract number and ceiling.
  - Seed 5 fictional companies.

Permissions:

- `pmo-team` manages the workspace;
- the IT units (subunits included) may report risks and change requests;
- `project-manager` may start invoices;
- `finance-team` sees invoices;
- `it.deputy` and `ceo` read risks and invoices (the sheba masked) and monitor the four processes, so the PMO's
  dashboard reads for them as for the PMO; they see the workspace (view only, granted last: of its lists only
  «پیمانکاران», which inherits it, reads for them, its sheba masked), so they open those lists from «فضاهای کاری»;
- `managers` may start charters.

Processes:

1. **`risk` «ثبت و پایش ریسک»**. The case form `risk` is the risk register.
   - Fields:
     - project (lookup → projects; fills the project manager into a user field `projectManager`);
     - title, category, description, causes, consequences;
     - probability and impact (1–5);
     - score (calculated, probability × impact);
     - level (calculated: ≥15 بحرانی، ≥8 بالا، ≥4 متوسط، otherwise کم);
     - risk owner (user), response strategy (اجتناب/کاهش/انتقال/پذیرش), actions, deadline;
     - monitoring notes, closed on.
   - Steps: start (reporter: project to consequences) → «ارزیابی ریسک» (assignment variable `projectManager`:
     probability, impact, owner, strategy) → if score ≥ 12, «تصمیم کمیتهٔ ریسک» (candidates `risk-committee`: decision,
     budget, note) → «اجرای اقدامات پاسخ» (variable `riskOwner`: actions taken, evidence file) → «تأیید و بستن ریسک»
     (sameAs the assessment: approve closes it, reject returns to the actions) → end.
2. **`invoice` «تأیید صورتحساب پیمانکار»**.
   - Fields:
     - project (lookup), contractor (lookup; fills the sheba);
     - invoice number and date, period/services;
     - amount (currency, ریال), VAT 10% (calculated), total (calculated);
     - accepted progress %, invoice file;
     - accounting fields: account code, voucher number;
     - payment fields: payment date, tracking number.
   - Steps: start (project-manager) → «کنترل دفتر مدیریت پروژه» (pmo-manager: approve / «نیاز به اصلاح», which goes to
     «اصلاح صورتحساب» by the initiator and back) → if total > ۲٬۰۰۰٬۰۰۰٬۰۰۰ ریال, «تأیید معاون فناوری» (unitManager of
     `it`; «تأیید مدیرعامل», unitManager of the root, instead when the IT deputy did the control — the PMO's head's own
     invoice, by the four-eyes rule) → «بررسی و ثبت سند مالی» (accountant) → «پرداخت» (treasurer) → notify the
     initiator → end.
3. **`change-request` «درخواست تغییر»**.
   - Fields: project (lookup → `projectManager`), title, type (دامنه/زمان/هزینه/فنی), description, justification,
     urgency, attachment.
   - Steps: start → «تحلیل اثر» (variable `projectManager`: time impact in days, cost impact, scope/quality impact,
     risks, recommendation) → «تصمیم کمیتهٔ کنترل تغییرات» (candidates `ccb`; outcomes approve/reject/defer through an
     exclusive gateway) → on approve, «اعمال تغییر در برنامه» (sameAs the analysis: baseline updated, new end date) →
     notify the initiator → end.
4. **`project-charter` «منشور و شروع پروژه»**.
   - Fields: name, code, requesting unit, sponsor, goals, scope, out of scope, deliverables, budget, start/end dates,
     stakeholders, initial risks.
   - Steps: start (managers) → «بررسی دفتر مدیریت پروژه» (pmo-manager: priority and assessment; approve / return for
     correction to the initiator) → «تأیید معاون فناوری» (unitManager `it`) → if budget > ۱۰٬۰۰۰٬۰۰۰٬۰۰۰ ریال,
     «تأیید مدیرعامل» (a charter the IT deputy reviewed in the PMO's place goes from the review to «تأیید مدیرعامل»,
     whatever its budget) → «تعیین مدیر پروژه» (pmo-manager: a project manager user, required) → a project record created in
     `projects` (formRecord connector, if it can create; otherwise this step's task form) → notify the chosen manager
     and the initiator → end.

### 4.6 Workspace «مدیریت اسناد و مکاتبات» (D, key `edms`, colour orange)

Document libraries:

- «آیین‌نامه‌ها و دستورالعمل‌ها»: everyone reads; `doc-reviewers` and `secretariat-team` edit.
- «قراردادها»: confidential; `legal-expert`, `finance-team` and `managers` read.
- «بایگانی مکاتبات»: `secretariat-team`.

Seed 5–6 Persian documents as PDFs made with `Core/Pdf` (title, sections, paragraphs; fictional text), so search finds
them: leave policy, information security policy, project management method, records retention guideline, and one sample
contract in «قراردادها». The libraries' AI stays off; the guide says how to switch it on to show RAG.

Processes:

1. **`doc-approval` «تأیید و انتشار سند»**.
   - Fields: title, type (آیین‌نامه/دستورالعمل/روش اجرایی/فرم/گزارش), revision, owner unit, confidentiality
     (عادی/داخلی/محرمانه), summary, file (required), valid until, keywords.
   - Steps: start (everyone) → «بازبینی کیفی» (candidates `doc-reviewers`: approve / «نیاز به اصلاح», which goes to
     «اصلاح سند» by the initiator and back) → «تأیید مدیر واحد مالک» (unitManager, unitFrom variable = owner unit; when
     the reviewer manages that unit, the manager above the reviewer, previousAssigneeManager) → if محرمانه, «تأیید حقوقی»
     (legal-expert; left out when legal's head reviewed or approved it, or sent it and the CEO approved it as its unit's
     manager) → «ثبت و انتشار» (secretariat: document number, publication date) → notify → end.
2. **`incoming-letter` «نامهٔ وارده و ارجاع»**.
   - Fields: registration date (default today), sender organisation, sender's letter number and date, subject, summary,
     urgency (عادی/فوری/آنی), classification, receiving unit (orgUnit), letter scan (file), attachments.
   - Steps: start (secretariat-team) → «بررسی و ارجاع» (unitManager, unitFrom variable = the receiving unit: «ارجاع به»
     user (required), the manager's note, reply deadline) → «اقدام و تهیهٔ پاسخ» (variable = «ارجاع به»: draft reply,
     reply attachment, written reply needed yes/no) → «تأیید پاسخ» (sameAs the referral: approve, or reject back to the
     expert) → if a written reply is needed, «ثبت و ارسال نامهٔ صادره» (secretariat: outgoing number, send date,
     method) → end.
3. **`doc-loan` «درخواست امانت سند»**.
   - Fields: document title/number, physical or electronic, reason, days, needed on.
   - Steps: start (everyone) → «تأیید مدیر مستقیم» (initiatorManager) → «بررسی بایگانی» (archivist: available, the
     document's classification, shelf) → if محرمانه, «تأیید حقوقی» (legal-expert; not for legal's head's own request,
     which the CEO approved as his manager) → «تحویل سند» (archivist: handed over
     on, return due calculated) → «بازگشت سند» (archivist: returned on, condition) → end.

### 4.7 Sample cases (each owner, in `SeedCases`)

- Per process, **2 completed cases** following the presentation path, plus the reject path once in leave and invoice,
  so reports and the timeline have something to show.
- **1–2 cases waiting** at a telling step:
  - leave at «تأیید مدیر مستقیم» for dev.head;
  - invoice at «پرداخت»;
  - a letter at «بررسی و ارجاع»;
  - a risk at the committee;
  - a clearance at «تسویهٔ مالی» for the accountant (a former training expert, who heads no unit) and a physical loan
    handed over and not yet back at «بازگشت سند» for the archivist, so the tiles of work in progress count something.
- Leave and incoming letters have five cases or more begun within the last 60 days (six and five), so the
  daily insights show HR and the secretariat a bottleneck as they show the project office the risks'.
- One of the two recruitment requests ends at the interview without hiring («بدون استخدام»), so the recruitment funnel
  narrows at «صدور حکم و قرارداد».
- The risk register spans the four levels (two closed risks below the committee, «متوسط» and «کم», beside the «بالا»
  and «بحرانی» ones), so «ریسک‌ها بر اساس دسته و سطح» draws each level in its colour.
- The two charts of the HR dashboard that draw the types of leave give each type one colour (`categoryColors`: استحقاقی
  blue, استعلاجی orange, ساعتی teal, بدون حقوق violet), not the slot each chart happens to give it.
- A few records in the lists.

Every case is driven through the engine as the people themselves (`StartCase` / `CompleteTask`), so seeding proves each
path works. Each step takes the time it would have happened, on the organisation's working days and hours in the weeks
before the build (`DemoContext.At`, `OnLastWorkingDay`, `Ago`, `Later`; `DemoTimes` dates what it wrote once all cases are
seeded), so durations, timelines and deadlines read like a bank's and the waiting steps came in a few working hours before
the build; no escalation reassigns anyone, because the package is imported weeks later.

What the process analysis and the dashboards measure of the samples is the same whatever day and hour the package is
built, as docs/DEMO_FA.md quotes it:

- `At` counts working days back from `DemoContext.HistoryEnd`, the first day of the last weekend before the build (whole
  weeks earlier while an official holiday on a working weekday falls in the `CaseWeeks` = 4 weeks before it, which hold
  every case step), so the history's days fall on the same weekdays and as many calendar days apart;
- the waiting invoice, risk, clearance and loan, whose earlier steps are measured, take them on the last working day whose
  hours had ended (`OnLastWorkingDay`), as many hours apart;
- the cases waiting at their first step come in a few working hours before the build (`Ago`), which nothing measures.

Nor may a step that still waits be within an hour of its goal or deadline (`DemoTimes.Ahead`) whatever the day and hour
the package is built. `OnLastWorkingDay` takes the same day until the end of the next working day's hours, so a step
waiting since `clock` on it needs its goal (80 % of the deadline) more working time ahead than the rest of that day's hours
and a whole working day, (15:30 − clock) + 8 hours: the invoice's payment (since 14:20, two working days: the goal 12.8
hours on) and the risk committee (since 13:10, three) hold, and the clearance's finance step, waiting since the case began
at 08:30, has three working days — two would put its goal at 13:18 of the next working day, at hand for a package built
from 12:18 until the end of that day's hours. A deadline in calendar time (the loan's return: the days asked for, 24/7) lies
as far after its step whatever day the step took, so the build that takes the working day before the longest break between
working days sees it nearest: ten days, from Wednesday 26 Esfand to Saturday 7 Farvardin, in a year whose last day,
29 Esfand, is a Saturday (1405, 1411, 1422 …: 6, 11 or 17 years apart). The loan's two weeks hold even then — its goal,
eleven days and 4 h 48 min after 13:10, lies a day and 2 h 28 min past the end of that Saturday's hours —, where one week's
would have passed before those hours begin. A step of `Ago` lies as much working time before the build's working moment
(now, or the end of the last working day) at every hour, so what it waits for must lie an hour and a quarter of working
time or more after that moment (an hour after the build's end, which the check puts a quarter of an hour after its start,
below): the leave (an hour and a half in, one working day: its goal 4 h 54 min after it), the letter (two hours in, one day:
4 h 24 min, the nearest of all) and the document under review (three hours in, two days: 9 h 48 min) hold. A step of `At`
keeps its time until the history moves on, a week or, after a holiday, weeks later; no waiting step is laid there.

`DemoTimes` holds every layout to that, whatever the day and hour the demo is seeded at, and fails the seeding at every
build otherwise, naming the case, the step and the builds it would be at hand for; `Demo/DemoTimesCheckTests.cs` lays out
steps that only another build shows at hand and sees each refused, and the same steps with deadlines long enough taken.
Of each step still waiting it checks:

- its goal and deadline an hour or more after this build's end (the later of the database's clock and the engine's);
- the same at the end of the build that would lay it out nearest them, which comes `DemoTimes.Seeding` — a quarter of an
  hour — after that build's start, or this seeding's own time when it took longer (the demo seeds in 15–20 s on four
  shared cores, and in 12 s, draining in 7 more, on the Windows runner of CI): so the check of a build's own end refuses
  nothing this one takes, and a layout fails at every hour or at none (a slower seeding asks its own time of every
  layout). That build is, for a step of (or of `Later` after one, which goes as the stretch it follows: after
  `OnLastWorkingDay` it stays on that day, which a build takes from the end of its hours)
  - `OnLastWorkingDay` with a deadline in working time: the latest build that takes the same day
    (`DemoTimeStretch.Latest`); the goal lies as much working time past the latest build that takes any other day, so a
    night (16 hours) or more past it once past it at all;
  - `OnLastWorkingDay` with a deadline in calendar time: the latest build that takes the working day before the longest
    break between working days;
  - `Ago` with a deadline in working time: a build at the start of a working day (`DemoTimeStretch.Anchor`);
  - `Ago` with a deadline in calendar time: a build after the longest nights in a row that its working time back can reach
    over — one for each day's hours it reaches into, as `Ago`'s time begins a day's hours, never ends the day before's;
    after `Later`, whose time may end them, one for each whole day's hours and one more (no waiting step has either);
  - the seeding's own clock (a step written outside `At`, `OnLastWorkingDay` and `Ago`; none waits): as `Ago` with no
    working time back — for a deadline in calendar time, the build it came in;
- that it does not wait since an `At`: such a step is refused if it has a goal or a deadline, however far off (one with
  neither is never at hand).

The breaks and nights between working days are those of the build's weekly days off and hours («تقویم کاری»: a demo
build's are the defaults, Saturday to Wednesday, 7:30–15:30), its holidays and the fixed holidays of every year. The
database knows the fixed holidays of a few years: the server's start-up seeds this and next Jalali year's by the machine's
clock, the demo's seeding the build's year, the year before and the year after; past them it knows none, so the check takes
the fixed holidays of every year from the code (`Seeder.FixedHolidaysOf`) over the 231 years in which their weekdays
recur, the year before the build's first. No lunar holiday is seeded anywhere — an administrator adds them in «تقویم کاری»
each year —, so a demo build, made in a fresh database, has none, and the check knows of them only what the build's own
calendar holds.

`Demo/DemoTimesTests.cs` seeds the demo with the clock pinned to the builds nearest those goals — a minute before the end
of a Wednesday's and of a Saturday's hours, a Thursday (the weekend's first day, on which the history ends), the first
Saturday after the Nowruz holidays before its hours (the history moved back weeks; the same last working day and working
moment as every build on the days off before it), and a minute after the hours of the last working day before Nowruz —
and reads the guide's process analysis table, the HR dashboard's clearance tile, the insights of the risks, the leave
requests and the incoming letters, and the case numbers the guide quotes.

A history that reaches back across Nowruz keeps the year before's holidays and numbers: the seeder adds the fixed official
holidays of the build's Jalali year, the year before and the year after (the server's start-up seeds only this and next
year's), and `DemoTimes` numbers each process's cases again by the Jalali year each began in (a case begun in Esfand of a
package built in Farvardin 1406 is `LV-1405-…`), leaving the counters at each year's last number so the presenter's next
case takes its own year's; the notifications and the seeder's notes name the new numbers, and HR's contract and clearance
certificate numbers are papers of their own, not the case's. `DemoTimesTests` seeds on 2 Farvardin on a server installed
that year to check it.

The sample papers' PDF files carry the build's moment as the time they were made (`ToPdf(ctx.BuiltAt)`), so a paper the
seeding makes twice (the file a request carries and the document published from it) is one file in the store, and every
build holds as many users, cases, records, documents and files as docs/DEMO_FA.md says (`DemoTimesTests` reads them as
the seeding leaves them, `DemoFixture.Counts`).

### 4.8 Scenario tests (each owner, own test file)

`server/tests/Raval.Tests/Demo/Demo<Workspace>Tests.cs` on `TestApp`:

1. Run the seeder.
2. Over HTTP, sign in as the demo people with the demo password, and for every process:
   - start it as the presentation's initiator;
   - at each step, check the task is in the kartable of exactly the expected person, and complete it with the
     outcome / data of the presentation path;
   - check the case ends in the expected end;
   - check the reject or rework path once.
3. Check every form and process is published with no lint errors, and that a person outside a workspace cannot start
   its processes.

B1 provides the shared helpers in `Demo/DemoScenario.cs`. `Demo/DemoPathsTests.cs` drives every published process to
its end for everyone who may start it, on every branch, and checks that nobody approves a case twice: no person
completes two approval steps of one case (a design that would ask them to sends the second to the manager above, or
leaves it out when what it asks has been given).

The demo dates its samples from `DemoContext.Today`, Tehran's day by the engine's clock (`ProcessClock`), and its reports
and alerts take no calendar period (this year, this month …), only a rolling one (the last twelve months): a package
built in Farvardin and shown then or months later draws all its sample data. `Demo/DemoReportsTests.cs` seeds the demo on
2 Farvardin with the clock pinned and runs every report shown that day and half a year later.


## 5. UI/UX refresh (E) — central and cheap

**Theme** (`web/src/app/theme.ts`, plus one small global CSS file).

Tokens:

| Token | Value |
|---|---|
| colorPrimary | `#4263eb` |
| colorInfo | `#4263eb` |
| colorSuccess | `#12b886` |
| colorWarning | `#f59f00` |
| colorError | `#e03131` |
| colorBgLayout | `#f4f6fb` |
| borderRadius | 10 (8 small, 14 large) |
| controlHeight | 36 |
| fontFamily | as today |

Components:

- **Button:** primary with a soft shadow `0 4px 12px rgba(66,99,235,.25)`, and a gradient
  `linear-gradient(135deg,#4263eb,#5f3dc4)` through a class on primary buttons; font weight 500.
- **Card:** no border, radius 14, shadow `0 1px 2px rgba(16,24,40,.04), 0 6px 20px rgba(16,24,40,.06)`.
- **Table:** header `#f8f9fc`, row hover `#f1f4ff`.
- **Tag:** rounded.
- **Menu and Layout:** a dark indigo sider `linear-gradient(180deg,#1b2559,#2b3a8c)` with white text, and the selected
  item as a soft pill `rgba(255,255,255,.14)` with an accent bar.
- **Header:** white with a hairline shadow.

Pages:

- **PageHeader:** a 20px/600 title, an optional soft icon badge, and actions aligned at the end.
- **Sign-in page:** a split layout, with a gradient brand panel (the Persian lockup — the mark and «روال» — and one
  line) and the form card; the quick sign-in of §3 goes under the card.
- **The brand's mark** (`raval/branding`, its README.md: colours, clear space, smallest sizes): the calligraphic «و» of
  the logotype, white on the brand's gradient tile. The app draws it from the masters' outlines (`app/Brand.tsx`:
  `BrandMark` beside the name at the head of the side menu, `BrandLockup` on the sign-in panel; hidden from screen
  readers, which read the name beside it); the favicon (`favicon.svg`, and `favicon.ico` of 16, 32 and 48 px), raval.exe
  and the installer carry it too (`packaging/windows/raval.ico`, made by `branding/icons.py`). An organisation's own
  logo stays where it is: the head of its PDF files.

Keep AntD components; change no page logic. The page tests must still pass.

**One palette:** pages have no accent colours of their own. A page's inline style takes the theme's tokens
(`theme.useToken()`: `colorPrimary`, `colorPrimaryBg`, `colorError`, `colorBorderSecondary` …) and a stylesheet AntD's
CSS variables with the theme's value as fallback (`var(--ant-color-primary, #4263eb)`: the diagrams' highlights in
`process.css` — done, current and failed steps in the success, primary and error colours —, the records page's board,
calendar and timeline in `views.css`). `app/palette.test.ts` refuses the first look's accents (`#1f4e8c` and its tints)
and AntD's default blue anywhere in `web/src`, and checks every fallback against the theme. Colours people choose
(board columns, workflow statuses), the charts' series, the infographics' themes, file-type icons and the kinds of a
BPMN diagram's elements are data, not accents.

**Diagrams** (`web/src/modules/process/bpmn/`): the BPMN designer and every viewer (a process's versions, the simple
designer's and the composer's previews, a case's diagram) draw each kind of element in a soft fill and a matching
stroke — start events green, end events red, other events amber, user, manual and plain tasks indigo, system tasks
(service, script, business rule, send, receive) violet, call activities and sub-processes slate, gateways orange, data
and notes neutral —, flows in a calm slate with clear arrowheads, labels in a dark ink in Vazirmatn, a faint band under
each step and a dotted grid that moves and scales with the diagram. `look.ts` holds the colours, `renderer.ts` (a
renderer over bpmn-js's) hands them to bpmn-js only where the model has no colours of its own, so colours set in the
model win and nothing of the look goes into the saved XML; `diagram.css` makes the palette, the context pad and the zoom
buttons the app's soft cards, their icons in the colours of what they add. A case's diagram is drawn in the quiet tone
(white steps, slate lines), so that `process.css`'s highlights — done green, current in the primary colour and failed red,
those two with a halo — are its only colour; on paper the grid, the band and the tools are left out.

**Permissions:** make them findable everywhere.

- Every item that has permissions shows a visible «دسترسی‌ها» button (`TeamOutlined` icon and text), next to its other
  main actions. Do not leave it only in the «…» menu. The items: process (list card or row, and the designer header),
  form (records page header and forms list rows), workspace, document library and folder, report, dashboard,
  connections.
- Its tooltip says what it decides, for example «چه کسانی این فرایند را ببینند، شروع کنند یا مدیریت کنند».
- In `PermissionsPanel`, show friendly names for the levels by item type, for example «شروع فرایند» for the level that
  starts a process and «ثبت فرم» for submit. Map them to the existing levels; add no new levels.

## 6. Integration (M)

**`raval demo-package [--out FILE] [--data-dir DIR] [--pg-bin DIR]`:**

1. Load raval.json, create a temporary database `raval_demo_<stamp>` (superuser), and use a temp data dir.
2. Build the host against them (`ServerHost.Build`, AI off, listening only on loopback or not at all), migrate and seed,
   and start the job workers.
3. Run `DemoSeeder.Run`, then wait until the queue is idle: document ingestion and notifications.
4. Stop. Empty the audit tables with the guard disabled: a demo needs no audit history. Drop the changes still waiting
   for their watchers' digest (`forms.watch_events`): sent at the package's first start, a digest of changes made days
   before the build would read in the bell as news of that moment.
5. Write the package with `BackupPackage.Write(kind: "demo")`, then drop the database and the temp dir.

It never touches the live database.

**Other work:**

- Merge A, B1→C→D, B2 and E. Generate the package here. Restore it into a fresh installation through
  `StagedRestore.ApplyPending`, sign in as demo people and run one path per workspace over HTTP. Run the whole server
  suite and the web checks.
- `raval/docs/DEMO_FA.md`, the Persian presentation guide:
  - install, then import the file;
  - the accounts and the password;
  - per process: who starts it, who does each step, and what to show;
  - how to switch AI on for a library to show RAG;
  - how to turn demo mode off.
- CI: the smoke test runs `raval demo-package` on the installed server, then restores it with the CLI and signs in as a
  demo person. The release step also attaches `Raval-Demo-<version>.ravbak`.
