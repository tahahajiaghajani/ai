import { useQuery } from "@tanstack/react-query";
import { reportsApi } from "./api";

/** The report catalog's query — the datasets the person may report on and their fields as they see them —: read by a hook or,
 * on a click, by `queryClient.fetchQuery` (a drill reads it the first time it needs it). */
export const catalogQuery = { queryKey: ["reports-catalog"], queryFn: reportsApi.catalog, staleTime: 60_000 };

/** The report catalog; `enabled` false: not read (yet). */
export function useCatalog(enabled = true) {
  return useQuery({ ...catalogQuery, enabled });
}
