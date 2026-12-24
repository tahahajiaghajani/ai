-- Sinanegar Publishers — members, digital works and what each member may open. Plain PostgreSQL, idempotent.
-- Never edit after it has shipped — add a new file instead.

-- the shop also carries digital works: audio books, podcasts, e-books and anything else a member reads or hears
alter table sinanegar_items drop constraint if exists sinanegar_items_kind_check;
alter table sinanegar_items add constraint sinanegar_items_kind_check check (kind in ('book', 'audio', 'podcast', 'ebook', 'digital', 'service'));

alter table sinanegar_works drop constraint if exists sinanegar_works_type_check;
alter table sinanegar_works add constraint sinanegar_works_type_check check (type in ('book', 'article', 'audio', 'podcast', 'ebook', 'library'));

-- a member signs in with a mobile number (or e-mail) and a password; `pass` is a salted scrypt hash, never the password
create table if not exists sinanegar_members (
  id uuid primary key default gen_random_uuid(),
  name text not null,
  phone text not null unique,
  email text not null default '',
  pass text not null,
  status text not null default 'active' check (status in ('active', 'blocked')),
  -- raised to end every open session of the member (new password, blocked, «sign out everywhere»)
  epoch integer not null default 1,
  lang text not null default 'fa',
  note text not null default '',
  created_at timestamptz not null default now(),
  seen_at timestamptz
);
create unique index if not exists sinanegar_members_email on sinanegar_members (lower(email)) where email <> '';
create index if not exists sinanegar_members_list on sinanegar_members (created_at desc);

-- the parts of a digital work: chapters of an audio book, episodes of a podcast, the file of an e-book, pages to read.
-- source: upload (bytes behind the vault, `store_key`) · url (a direct link kept elsewhere) · text (read on the site)
create table if not exists sinanegar_parts (
  id uuid primary key default gen_random_uuid(),
  item_id uuid not null references sinanegar_items (id) on delete cascade,
  sort integer not null default 0,
  kind text not null check (kind in ('audio', 'file', 'text')),
  title_fa text not null,
  title_en text not null default '',
  source text not null check (source in ('upload', 'url', 'text')),
  store_key text not null default '',
  url text not null default '',
  body_fa text not null default '',
  body_en text not null default '',
  name text not null default '',
  mime text not null default '',
  size bigint not null default 0,
  seconds integer not null default 0,
  -- a sample is open to every visitor; the rest only to members the work has been opened for
  sample boolean not null default false,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
create index if not exists sinanegar_parts_item on sinanegar_parts (item_id, sort, created_at);

-- what has been opened for whom: by the manager, from an order, or taken by the member when the work is free
create table if not exists sinanegar_access (
  member_id uuid not null references sinanegar_members (id) on delete cascade,
  item_id uuid not null references sinanegar_items (id) on delete cascade,
  source text not null default 'admin' check (source in ('admin', 'order', 'free')),
  order_id uuid,
  created_at timestamptz not null default now(),
  primary key (member_id, item_id)
);
create index if not exists sinanegar_access_item on sinanegar_access (item_id);

-- an order placed while signed in belongs to that member (a guest's order has none)
alter table sinanegar_orders add column if not exists member_id uuid references sinanegar_members (id) on delete set null;
create index if not exists sinanegar_orders_member on sinanegar_orders (member_id, created_at desc);

alter table sinanegar_members enable row level security;
alter table sinanegar_parts enable row level security;
alter table sinanegar_access enable row level security;
