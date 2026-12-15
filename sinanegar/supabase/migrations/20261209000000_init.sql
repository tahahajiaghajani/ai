-- Sinanegar Publishers — first schema. Plain PostgreSQL (13+): runs unchanged on Supabase and on any other host.
-- Idempotent; never edit after it has shipped — add a new file instead.
-- Row level security is on with no policies: only the app's own connection (the tables' owner) reads and writes.

create table if not exists sinanegar_settings (
  key text primary key,
  value jsonb not null,
  updated_at timestamptz not null default now()
);

-- one row per uploaded picture or file; the bytes live behind the storage driver (sinanegar_blobs by default)
create table if not exists sinanegar_media (
  id uuid primary key default gen_random_uuid(),
  kind text not null check (kind in ('image', 'file', 'private')),
  mime text not null,
  name text not null default '',
  w integer not null default 0,
  h integer not null default 0,
  widths integer[] not null default '{}',
  blur text,
  size integer not null default 0,
  created_at timestamptz not null default now()
);

create table if not exists sinanegar_blobs (
  key text primary key,
  mime text not null,
  bytes bytea not null,
  size integer not null,
  created_at timestamptz not null default now()
);

-- the shop: books to buy and services to order
create table if not exists sinanegar_items (
  id uuid primary key default gen_random_uuid(),
  kind text not null check (kind in ('book', 'service')),
  slug text not null unique,
  title_fa text not null,
  title_en text not null default '',
  byline_fa text not null default '',
  byline_en text not null default '',
  summary_fa text not null default '',
  summary_en text not null default '',
  body_fa text not null default '',
  body_en text not null default '',
  price integer check (price is null or price >= 0),
  old_price integer check (old_price is null or old_price >= 0),
  stock integer check (stock is null or stock >= 0),
  specs jsonb not null default '{}',
  cover uuid,
  gallery uuid[] not null default '{}',
  published boolean not null default false,
  featured boolean not null default false,
  sort integer not null default 0,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
create index if not exists sinanegar_items_list on sinanegar_items (published, sort, created_at desc);

-- published works: books, articles, audio books, e-books, digital library
create table if not exists sinanegar_works (
  id uuid primary key default gen_random_uuid(),
  type text not null check (type in ('book', 'article', 'audio', 'ebook', 'library')),
  slug text not null unique,
  title_fa text not null,
  title_en text not null default '',
  byline_fa text not null default '',
  byline_en text not null default '',
  summary_fa text not null default '',
  summary_en text not null default '',
  body_fa text not null default '',
  body_en text not null default '',
  specs jsonb not null default '{}',
  cover uuid,
  gallery uuid[] not null default '{}',
  file uuid,
  link text not null default '',
  published boolean not null default false,
  sort integer not null default 0,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
create index if not exists sinanegar_works_list on sinanegar_works (published, type, sort, created_at desc);

-- «رویدادها»: news, events, notes
create table if not exists sinanegar_posts (
  id uuid primary key default gen_random_uuid(),
  slug text not null unique,
  title_fa text not null,
  title_en text not null default '',
  excerpt_fa text not null default '',
  excerpt_en text not null default '',
  body_fa text not null default '',
  body_en text not null default '',
  place_fa text not null default '',
  place_en text not null default '',
  event_date date,
  tags text[] not null default '{}',
  cover uuid,
  gallery uuid[] not null default '{}',
  published boolean not null default false,
  pinned boolean not null default false,
  published_at timestamptz,
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
create index if not exists sinanegar_posts_list on sinanegar_posts (published, pinned desc, published_at desc);

-- orders are only registered here: no online payment
create table if not exists sinanegar_orders (
  id uuid primary key default gen_random_uuid(),
  code text not null unique,
  status text not null default 'new' check (status in ('new', 'confirmed', 'processing', 'sent', 'done', 'cancelled')),
  name text not null,
  phone text not null,
  email text not null default '',
  address text not null default '',
  postal text not null default '',
  note text not null default '',
  lines jsonb not null,
  total integer not null default 0,
  quoted integer not null default 0,
  lang text not null default 'fa',
  admin_note text not null default '',
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
create index if not exists sinanegar_orders_list on sinanegar_orders (status, created_at desc);

-- collaboration requests and messages from the contact page
create table if not exists sinanegar_requests (
  id uuid primary key default gen_random_uuid(),
  code text not null unique,
  kind text not null,
  status text not null default 'new' check (status in ('new', 'seen', 'answered', 'closed')),
  name text not null,
  phone text not null default '',
  email text not null default '',
  org text not null default '',
  subject text not null default '',
  message text not null default '',
  link text not null default '',
  file uuid,
  lang text not null default 'fa',
  admin_note text not null default '',
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now()
);
create index if not exists sinanegar_requests_list on sinanegar_requests (status, created_at desc);

-- fixed-window counters of the rate limiter (keys are hashes, never raw addresses)
create table if not exists sinanegar_rate (
  key text primary key,
  start timestamptz not null,
  count integer not null
);

alter table sinanegar_settings enable row level security;
alter table sinanegar_media enable row level security;
alter table sinanegar_blobs enable row level security;
alter table sinanegar_items enable row level security;
alter table sinanegar_works enable row level security;
alter table sinanegar_posts enable row level security;
alter table sinanegar_orders enable row level security;
alter table sinanegar_requests enable row level security;
alter table sinanegar_rate enable row level security;
