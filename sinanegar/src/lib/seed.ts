import "server-only";
import type { Db } from "@/lib/db";
import { SERVICE_SEEDS } from "@/content/demo";

/**
 * Runs once, right after the first schema is created: the owner's own list of services goes into the shop
 * (unpriced — «پس از بررسی اعلام می‌شود»), so the shop is not empty on day one. The manager may edit or delete them.
 */
export async function seedOnce(d: Db): Promise<void> {
  const done = await d.query("select 1 from sinanegar_settings where key = 'seeded'");
  if (done.length) return;
  let sort = 100;
  for (const s of SERVICE_SEEDS) {
    await d.query(
      `insert into sinanegar_items (kind, slug, title_fa, title_en, byline_fa, byline_en, summary_fa, summary_en, published, featured, sort)
       values ('service', $1, $2, $3, $4, $5, $6, $7, true, $8, $9) on conflict (slug) do nothing`,
      [s.slug, s.title.fa, s.title.en, s.byline.fa, s.byline.en, s.summary.fa, s.summary.en, sort < 130, sort],
    );
    sort += 10;
  }
  await d.query(`insert into sinanegar_settings (key, value) values ('seeded', '"1"'::jsonb) on conflict (key) do nothing`);
}
