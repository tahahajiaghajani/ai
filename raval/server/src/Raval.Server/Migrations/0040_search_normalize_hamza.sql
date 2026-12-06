-- Search normalisation folds hamza carriers into their letters, so «مسئول/مسؤول/مسوول», «رئیس/رییس», «مسائل/مسایل» and
-- «پائیز/پاییز» find each other; the same rule as PersianText.Normalize and the browser's normalize
-- (tests/Raval.Tests/Core/normalize-cases.json holds all three to it):
--   * dropped: «ء», tatweel and the Arabic combining marks U+064B–U+065F (vowel marks, shadda, sukun, maddah, hamza
--     above and below …) and U+0670;
--   * «ئ» before «و» is «و» («مسئول» = «مسوول»), elsewhere «ی»; «ؤ» is «و»; «أ إ آ ٱ ٲ ٳ» are «ا»;
--   * Arabic yeh and kaf are the Persian ones, «ۀ ة ۂ» are «ه», Persian and Arabic digits are Latin, a ZWNJ is a
--     space, letters are lower case.
-- docs.index_text (this, without zero-width joiners and direction marks) follows it unchanged.
create or replace function core.fa_normalize(t text) returns text
language sql immutable parallel safe as $$
  select lower(translate(
    replace(
      translate(coalesce(t, ''),
        E'\u0621\u0640\u064B\u064C\u064D\u064E\u064F\u0650\u0651\u0652\u0653\u0654\u0655\u0656\u0657\u0658\u0659\u065A\u065B\u065C\u065D\u065E\u065F\u0670',
        ''),
      E'\u0626\u0648', E'\u0648\u0648'),
    E'\u064A\u0649\u0626\u0643\u06C0\u0629\u06C2\u0623\u0625\u0622\u0671\u0672\u0673\u0624\u0660\u0661\u0662\u0663\u0664\u0665\u0666\u0667\u0668\u0669\u06F0\u06F1\u06F2\u06F3\u06F4\u06F5\u06F6\u06F7\u06F8\u06F9\u200C',
    E'\u06CC\u06CC\u06CC\u06A9\u0647\u0647\u0647\u0627\u0627\u0627\u0627\u0627\u0627\u0648' || '01234567890123456789 '))
$$;

-- What was stored or indexed with the earlier form — expression indexes on the function, the documents' and chunks'
-- search vectors, the search text of form records — is rebuilt in the background by core.search_rebuild
-- (SearchRebuildJob), so start-up does not wait for it on a large database: only a database that already holds data
-- needs it (a new one is empty here).
do $$
begin
  if exists (select 1 from iam.users) then
    insert into core.jobs (id, lane, kind, payload, priority, dedupe_key, max_attempts)
    values (gen_random_uuid(), 'system', 'core.search_rebuild', '{}'::jsonb, 0, 'core.search_rebuild', 10)
    on conflict (dedupe_key) where dedupe_key is not null and status in ('queued','running') do nothing;
  end if;
end $$;
