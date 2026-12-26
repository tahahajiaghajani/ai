-- The composer's directory finds people by the names a text says (docs/spec/COMPOSER.md §3.3): a whole name in a role's words
-- or anywhere in a description («مدیر مالی حسین موسوی»), a family name after a role («مدیر منابع انسانی خانم رضایی»), the
-- person a step names («آقای محمدی»: names holding a word of it or near it by trigrams). ComposerDirectory takes the runs of the
-- text's words and looks each up in the first two, and a person's name through the third, so a step costs a few lookups however
-- many people the organisation has; it used to read every active person for every step. Expressions as the directory writes them;
-- core.search_rebuild rebuilds them with the other indexes on the normalisation. Idempotent.
create index if not exists users_name_norm_idx on iam.users (core.fa_normalize(btrim(display_name)))
  where deleted_at is null and status = 'active';
create index if not exists users_family_norm_idx on iam.users
  (core.fa_normalize(substring(btrim(display_name) from position(' ' in btrim(display_name)) + 1)))
  where deleted_at is null and status = 'active';
create index if not exists users_name_trgm_idx on iam.users using gin (core.fa_normalize(display_name) gin_trgm_ops)
  where deleted_at is null and status = 'active';
