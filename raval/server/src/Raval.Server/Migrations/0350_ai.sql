-- AI platform (module ai, 035x): bookkeeping columns on providers, usage details for the metrics and the usage
-- report, embedding dimensions learned from providers, and the row of the bundled llama.cpp runtime ("managed"
-- provider: its models come from <data>/models/models.json, its address from the runtime).

alter table ai.providers add column if not exists created_by uuid;
alter table ai.providers add column if not exists updated_at timestamptz not null default now();
alter table ai.providers add column if not exists updated_by uuid;

alter table ai.usage add column if not exists capability text;
alter table ai.usage add column if not exists ttft_ms int;
create index if not exists usage_feature_idx on ai.usage (feature, at desc);
create index if not exists usage_status_idx on ai.usage (status, at desc);

-- output size of an embedding model, learned from the model file or the first answer (docs re-embed on change)
create table if not exists ai.model_dims (
  model       text primary key,
  dims        int not null,
  updated_at  timestamptz not null default now()
);

insert into ai.providers (id, name, kind, priority, max_concurrency)
values ('00000000-0000-0000-0035-000000000001', 'موتور محلی (llama.cpp)', 'managed', 0, 4)
on conflict (id) do nothing;
