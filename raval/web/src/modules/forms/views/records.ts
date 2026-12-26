// Records in calendars and timelines (pure): their dates, the days they cover, the values a drag sets, their titles.
import { formatSystem, formatValue } from "@/components/forms/format";
import type { FieldComponent } from "@/components/forms/schema";
import { addDays, dayOf, diffDays, shiftValue, SYSTEM_DATES, tehranInstant, type DateKind } from "./dates";
import type { LayoutRecord } from "./types";

export type FieldMap = Map<string, FieldComponent>;

/** The record's own dates are instants; a form's date field holds a day, its datetime field an instant. */
export const dateKind = (key: string, f?: FieldComponent): DateKind => (key in SYSTEM_DATES || f?.type === "datetime" ? "datetime" : "date");

export function dateValue(r: LayoutRecord, key: string): string | null {
  const sys = SYSTEM_DATES[key];
  const v = sys ? r[sys.prop] : r.data?.[key];
  return typeof v === "string" && v ? v : null;
}

/** A date a drag may change: a field of the form (not the record's own dates) whose value the person reads unmasked. */
export const movableDate = (key: string | null | undefined, r?: LayoutRecord): key is string => !!key && !(key in SYSTEM_DATES) && !r?.masked?.includes(key);

export interface Span {
  start: string;
  end: string;
}

/** The days an item covers: its start day to its end day (no end, or an end before the start: the start day alone). */
export function spanOf(r: LayoutRecord, start: string, end: string | null | undefined, fields: FieldMap): Span | null {
  const s = dayOf(dateKind(start, fields.get(start)), dateValue(r, start));
  if (!s) return null;
  const e = end ? dayOf(dateKind(end, fields.get(end)), dateValue(r, end)) : null;
  return { start: s, end: e && diffDays(s, e) >= 0 ? e : s };
}

/** Records on each day of [from, to] they cover, in the given order. */
export function placeOnDays(items: { record: LayoutRecord; span: Span }[], from: string, to: string): Map<string, LayoutRecord[]> {
  const days = new Map<string, LayoutRecord[]>();
  for (const { record, span } of items) {
    const first = diffDays(from, span.start) > 0 ? span.start : from;
    const last = diffDays(span.end, to) > 0 ? span.end : to;
    for (let d = first; diffDays(d, last) >= 0; d = addDays(d, 1)) {
      const list = days.get(d) ?? [];
      list.push(record);
      days.set(d, list);
    }
  }
  return days;
}

/**
 * What a drag sets: the start moved by startDays and the end by endDays, each keeping its kind (a day stays a day, an
 * instant keeps its Tehran time). An item without an end gets one when its end is dragged. Dates a drag may not change
 * are left out; an empty set means nothing to send.
 */
export function shiftSet(r: LayoutRecord, start: string, end: string | null | undefined, startDays: number, endDays: number, fields: FieldMap): Record<string, unknown> {
  const set: Record<string, unknown> = {};
  const startKind = dateKind(start, fields.get(start));
  const startValue = dateValue(r, start);
  if (startDays !== 0 && startValue && movableDate(start, r)) set[start] = shiftValue(startKind, startValue, startDays);
  if (end && endDays !== 0 && movableDate(end, r)) {
    const endKind = dateKind(end, fields.get(end));
    const endValue = dateValue(r, end);
    if (endValue) set[end] = shiftValue(endKind, endValue, endDays);
    else if (startValue) {
      const startDay = dayOf(startKind, startValue)!;
      set[end] = endKind === "date" ? addDays(startDay, endDays)
        : startKind === "datetime" ? shiftValue("datetime", startValue, endDays)
        : tehranInstant(addDays(startDay, endDays), 12 * 60); // noon in Tehran
    }
  }
  return set;
}

/** A field's value as text on a card (option labels, names, Jalali dates, Persian digits; masked values as masked). */
export function fieldText(key: string, r: LayoutRecord, fields: FieldMap): string {
  return key.startsWith("$") ? formatSystem(key, r) : formatValue(fields.get(key), r.data?.[key]);
}

/** A card's or bar's title: the chosen field, else the record's title, else its number. */
export function recordTitle(r: LayoutRecord, titleField: string | null | undefined, fields: FieldMap): string {
  const text = titleField ? fieldText(titleField, r, fields) : "";
  return text || r.title || r.number || "بدون عنوان";
}
