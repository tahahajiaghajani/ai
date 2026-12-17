import type { Metadata } from "next";
import { notFound } from "next/navigation";
import { requireAdminPage } from "@/lib/admin-auth";
import { hasDb } from "@/lib/db";
import { ENTITIES, isEntityKey } from "@/lib/schema";
import { formValues } from "@/components/admin/entity-data";
import { EntityForm } from "@/components/admin/entity-form";
import { ENTITY_PLACES } from "@/components/admin/nav";
import { NoDb, Page } from "@/components/admin/ui";

type Props = { params: Promise<{ entity: string }>; searchParams: Promise<Record<string, string | string[] | undefined>> };

export async function generateMetadata({ params }: Props): Promise<Metadata> {
  const { entity } = await params;
  return { title: isEntityKey(entity) ? ENTITY_PLACES[entity].add : "این صفحه پیدا نشد" };
}

/** A new entry of a collection. A kind in the address (?kind=audio, from the tab the manager was on) is preselected. */
export default async function NewEntity({ params, searchParams }: Props) {
  await requireAdminPage();
  const { entity } = await params;
  if (!isEntityKey(entity)) notFound();
  const place = ENTITY_PLACES[entity];
  const sp = await searchParams;
  const preset = Object.fromEntries(Object.entries(sp).filter((kv): kv is [string, string] => typeof kv[1] === "string"));
  return (
    <Page group={place.group} back={{ href: `/admin/${entity}`, label: place.label }} title={place.add}>
      {hasDb() ? <EntityForm entity={entity} id={null} initial={formValues(ENTITIES[entity], null, {}, preset)} /> : <NoDb />}
    </Page>
  );
}
