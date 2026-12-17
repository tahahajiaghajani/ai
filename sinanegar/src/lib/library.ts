import "server-only";
import { db, iso, type Row } from "@/lib/db";
import type { L } from "@/lib/i18n";
import { isUuid, mediaByIds, picOf } from "@/lib/media";
import { hasAccess } from "@/lib/access";
import { partsFor, partText } from "@/lib/parts";
import type { ItemKind, PartInfo, Pic, Specs } from "@/lib/types";

/**
 * «کتابخانۀ من»: the digital works that are open for one member. Read straight from the database on every
 * request (never cached, never shared between members). A work stays on the member's shelf even when the
 * manager takes it out of the shop window.
 */
export type Shelf = {
  id: string;
  kind: ItemKind;
  slug: string;
  title: L;
  byline: L;
  summary: L;
  body: L;
  specs: Specs;
  cover: Pic | null;
  parts: PartInfo[];
  openedAt: string;
  /** opened within the last week */
  fresh: boolean;
};

const l = (r: Row, k: string): L => ({ fa: String(r[`${k}_fa`] ?? ""), en: String(r[`${k}_en`] ?? "") });

async function shelves(rows: Row[]): Promise<Shelf[]> {
  const media = await mediaByIds(rows.map((r) => r.cover as string));
  const parts = await partsFor(rows.map((r) => String(r.id)));
  return rows.map((r) => {
    const m = isUuid(r.cover) ? media.get(r.cover) : undefined;
    return {
      id: String(r.id),
      kind: r.kind as ItemKind,
      slug: String(r.slug),
      title: l(r, "title"),
      byline: l(r, "byline"),
      summary: l(r, "summary"),
      body: l(r, "body"),
      specs: r.specs && typeof r.specs === "object" ? (r.specs as Specs) : {},
      cover: m ? picOf(m) : null,
      parts: parts.get(String(r.id)) || [],
      openedAt: iso(r.opened_at),
      fresh: !!r.fresh,
    };
  });
}

const SELECT = `select i.*, a.created_at as opened_at, (a.created_at > now() - interval '7 days') as fresh
  from sinanegar_access a join sinanegar_items i on i.id = a.item_id`;

export async function libraryOf(memberId: string): Promise<Shelf[]> {
  if (!isUuid(memberId)) return [];
  const d = await db();
  return shelves(await d.query(`${SELECT} where a.member_id = $1 order by a.created_at desc limit 500`, [memberId]));
}

/** one work of the member's library by its address, or null when it is not open for them */
export async function libraryWork(memberId: string, slug: string): Promise<Shelf | null> {
  if (!isUuid(memberId) || !slug) return null;
  const d = await db();
  const list = await shelves(await d.query(`${SELECT} where a.member_id = $1 and i.slug = $2`, [memberId, slug]));
  return list[0] ?? null;
}

/** the text of a reading part: a sample for anyone, the rest for a member the work is open for */
export async function readablePart(partId: string, memberId: string | null): Promise<{ title: L; body: L } | null> {
  const t = await partText(partId);
  if (!t) return null;
  if (!t.sample && !(memberId && (await hasAccess(memberId, t.itemId)))) return null;
  return { title: t.title, body: t.body };
}
