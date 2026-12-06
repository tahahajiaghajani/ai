// The map of Iran the reports draw a measure by provinces on (chart "map", options.ts): the provinces bundled with the app
// (public/maps/iran-provinces.json — Natural Earth, and NASA's SRTM for the Tunb islands it leaves out, both public domain;
// scripts/iran-map.py makes it), fetched from the server with the app's other files (no CDN: the servers are air-gapped)
// the first time a map is drawn and registered with ECharts as "iran" for every chart after it, the PNG copies of
// charts/png.ts too.
import { useEffect, useState } from "react";
import * as echarts from "echarts";
import { IRAN_MAP } from "./options";

export const IRAN_MAP_URL = `${import.meta.env.BASE_URL}maps/iran-provinces.json`;

let loading: Promise<void> | null = null;

export const iranMapReady = () => !!echarts.getMap(IRAN_MAP);

/** Fetches and registers the map once (a failed fetch is tried again next time). */
export function loadIranMap(): Promise<void> {
  if (iranMapReady()) return Promise.resolve();
  loading ??= fetch(IRAN_MAP_URL, { credentials: "same-origin" })
    .then((r) => {
      if (!r.ok) throw new Error(`HTTP ${r.status}`);
      return r.text();
    })
    .then((text) => echarts.registerMap(IRAN_MAP, JSON.parse(text)))
    .catch((e) => {
      loading = null;
      throw e;
    });
  return loading;
}

/** Whether a chart that needs the map can draw it now — it is loaded on first use — and why not when it could not be. */
export function useIranMap(needed: boolean): { ready: boolean; error: string | null } {
  const [state, setState] = useState<{ ready: boolean; error: string | null }>(() => ({ ready: iranMapReady(), error: null }));
  useEffect(() => {
    if (!needed || iranMapReady()) return;
    let live = true;
    loadIranMap().then(
      () => live && setState({ ready: true, error: null }),
      () => live && setState({ ready: false, error: "نقشهٔ ایران بارگیری نشد؛ صفحه را دوباره باز کنید یا نمودار دیگری انتخاب کنید." }),
    );
    return () => {
      live = false;
    };
  }, [needed]);
  return !needed || iranMapReady() ? { ready: true, error: null } : state;
}
