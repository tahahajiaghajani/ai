import type { Metadata } from "next";
import Link from "next/link";
import { notFound } from "next/navigation";
import { isAdmin, requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { getRow } from "@/lib/entities";
import { ENTITIES, fieldsOf, isEntityKey } from "@/lib/schema";
import { isDigital } from "@/lib/types";
import { Flash } from "@/components/admin/client";
import { formValues } from "@/components/admin/entity-data";
import { EntityForm } from "@/components/admin/entity-form";
import { ENTITY_PLACES } from "@/components/admin/nav";
import { NoDb, OutIcon, Page, Pill } from "@/components/admin/ui";

type Props = { params: Promise<{ entity: string; id: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

// an address that names no section or no row carries the title of the panel's not-found page, not «ویرایش»
export async function generateMetadata({ params }: Props): Promise<Metadata> {
  const { entity, id } = await params;
  const missing = { title: "این صفحه پیدا نشد" };
  if (!isEntityKey(entity)) return missing;
  if (hasDb() && (await isAdmin()) && !(await getRow(entity, id).catch(() => null))) return missing;
  return { title: "ویرایش" };
}

/** One entry of a collection: its form, the way to its page on the site, and — for a digital work — to its contents. */
export default async function EditEntity({ params, searchParams }: Props) {
  await requireAdminPage();
  const { entity, id } = await params;
  if (!isEntityKey(entity)) notFound();
  const place = ENTITY_PLACES[entity];
  const back = { href: `/admin/${entity}`, label: place.label };
  if (!hasDb())
    return (
      <Page group={place.group} back={back} title="ویرایش">
        <NoDb />
      </Page>
    );

  const found = await getRow(entity, id);
  if (!found) notFound();
  const { row, media } = found;
  const published = row.published === true;
  const digital = entity === "items" && isDigital(String(row.kind));
  // the switch is named in the words of the form itself («در سایت نمایش داده شود», «منتشر شود»)
  const showLabel = fieldsOf(ENTITIES[entity]).find((f) => f.name === "published")?.label ?? "در سایت نمایش داده شود";

  return (
    <Page
      group={place.group}
      back={back}
      title={String(row.title_fa || "بی‌عنوان")}
      actions={
        <>
          {published ? null : <Pill tone="muted">در سایت پنهان است</Pill>}
          {digital ? (
            <Link href={`/admin/digital/${row.id}`} className="ad-btn ad-btn-line">
              محتوای دیجیتال این اثر
            </Link>
          ) : null}
          {published ? (
            <a href={`${place.site}/${row.slug}`} target="_blank" rel="noopener" className="ad-btn ad-btn-line">
              دیدن در سایت
              <OutIcon />
            </a>
          ) : (
            // a hidden row has no page on the site: the way there is shown, closed, with the reason
            <span className="ad-btn ad-btn-line" aria-disabled="true" title={`تا «${showLabel}» روشن نشود، این صفحه در سایت نیست.`}>
              دیدن در سایت
              <OutIcon />
            </span>
          )}
        </>
      }
    >
      <Flash param="saved" text="ذخیره شد." />
      <EntityForm key={row.id} entity={entity} id={row.id} initial={formValues(ENTITIES[entity], row, media)} justSaved={(await searchParams).saved === "1"} />
    </Page>
  );
}
