-- People's skills (with a level) and work profiles, for skill-based and availability-aware assignment of process tasks.
-- iam.skills: the catalogue («تحلیل اعتبار», «ارزیابی وثیقه», «زبان انگلیسی») kept by the org-chart administrators.
-- iam.user_skills: who has which skill at which level (1 = آشنا … 5 = خبره).
-- iam.work_profiles: a person's own working days and hours (shift and part-time staff) and how many open tasks they
-- take at once; people without a profile follow the organisation's calendar and have no limit.

create table if not exists iam.skills (
  id          uuid primary key,
  code        text not null,
  name        text not null,
  category    text,
  description text,
  created_at  timestamptz not null default now(),
  updated_at  timestamptz not null default now(),
  deleted_at  timestamptz
);
create unique index if not exists skills_code_uq on iam.skills (code) where deleted_at is null;

create table if not exists iam.user_skills (
  user_id     uuid not null references iam.users(id) on delete cascade,
  skill_id    uuid not null references iam.skills(id) on delete cascade,
  level       smallint not null default 3,
  note        text,
  assigned_by uuid,
  assigned_at timestamptz not null default now(),
  primary key (user_id, skill_id),
  constraint user_skills_level_ck check (level between 1 and 5)
);
create index if not exists user_skills_skill_idx on iam.user_skills (skill_id, level desc);

create table if not exists iam.work_profiles (
  user_id     uuid primary key references iam.users(id) on delete cascade,
  capacity    int,                 -- at most this many open tasks at once (null = no limit)
  work_days   smallint[],          -- 0 = Saturday … 6 = Friday (null = the organisation's calendar)
  work_start  text,                -- 'HH:mm' Tehran time; a start after the end is a shift past midnight
  work_end    text,
  updated_by  uuid,
  updated_at  timestamptz not null default now(),
  constraint work_profiles_capacity_ck check (capacity is null or capacity between 1 and 1000),
  constraint work_profiles_hours_ck check ((work_start is null) = (work_end is null))
);
