import { QueryClient, type DefaultError, type QueryKey } from "@tanstack/react-query";
import { isWeb } from "./edition";

/** In the web edition every request costs: what a page rereads at a fixed pace is reread at most this often, and the
 *  progress of something under way at most so often. (What changes is told by the news: news.ts.) */
const PACE = 15_000;
const PROGRESS = 3000;

/** The server of the web edition is starting, or brings its database up to a new version: seconds, rarely a minute. */
export const isStarting = (e: any): boolean => e?.status === 503 && (e.code === "starting" || e.code === "migrating");

/** The app's query client: TanStack's with the app's defaults. */
export class AppQueryClient extends QueryClient {
  constructor() {
    super({
      defaultOptions: {
        queries: {
          staleTime: 15_000,
          refetchOnWindowFocus: false,
          retry: (n, e: any) => (isStarting(e) ? n < 40 : n < 2 && !(e?.status >= 400 && e?.status < 500)),
          retryDelay: (n, e) => (isStarting(e) ? 3000 : Math.min(1000 * 2 ** n, 30_000)),
        },
      },
    });
  }

  override defaultQueryOptions<TQueryFnData = unknown, TError = DefaultError, TData = TQueryFnData, TQueryData = TQueryFnData, TQueryKey extends QueryKey = QueryKey, TPageParam = never>(
    options: Parameters<typeof QueryClient.prototype.defaultQueryOptions<TQueryFnData, TError, TData, TQueryData, TQueryKey, TPageParam>>[0],
  ) {
    const o = super.defaultQueryOptions<TQueryFnData, TError, TData, TQueryData, TQueryKey, TPageParam>(options);
    const every = (o as any).refetchInterval;
    if (!isWeb() || !every || (options as any)._defaulted) return o;
    return { ...o, refetchInterval: typeof every === "function" ? slower(every) : Math.max(every, PACE) };
  }
}

const slower = (every: (q: any) => number | false | undefined) => (q: any) => {
  const ms = every(q);
  return ms ? Math.max(ms, PROGRESS) : ms;
};
