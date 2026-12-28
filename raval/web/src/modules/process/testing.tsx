// Test helpers of the process module (imported by *.test.tsx only): a jsdom page with antd (RTL), TanStack Query and a
// memory router, a fake /api behind fetch that records every call, and waiting for what the page does next.
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { App as AntApp, ConfigProvider } from "antd";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { createMemoryRouter, RouterProvider, type RouteObject } from "react-router";
import { afterEach, vi } from "vitest";

// Pages a test left mounted, unmounted after each test while its window still exists: React work they still have (a
// query answering, an effect's timer, a drawer's animation) would otherwise run after the test file's environment is
// gone and fail the whole run with "window is not defined", although every test passed.
const mounted = new Set<{ root: Root; div: HTMLElement }>();
afterEach(async () => {
  for (const page of [...mounted]) {
    mounted.delete(page);
    await act(async () => page.root.unmount());
    page.div.remove();
  }
});

export function setupDom() {
  (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
  if (!window.matchMedia)
    (window as any).matchMedia = (media: string) => ({
      matches: false, media, onchange: null, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => false,
    });
  if (!(globalThis as any).ResizeObserver)
    (globalThis as any).ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
}

/** The app's own query defaults (App.tsx): data stays fresh for 15 s, so a page opened soon after another reads its cache. */
export const appQueryClient = () => new QueryClient({ defaultOptions: { queries: { staleTime: 15_000, refetchOnWindowFocus: false, retry: false } } });

export interface ApiCall { method: string; path: string; query: URLSearchParams; body?: any }
/** A route's answer; <signal> is the request's, aborted when the page cancels it. */
type Handler = (body: any, query: URLSearchParams, signal?: AbortSignal) => unknown;

/** A handler's answer with a status of its own (a refusal: 403, 409 …) instead of 200. */
export class FakeReply {
  constructor(public status: number, public data: unknown) {}
}

/** The problem+json the server writes for a refused request. */
export const problem = (status: number, code: string, title: string) => new FakeReply(status, { status, code, title });

/** Replaces fetch with handlers keyed "METHOD /path" (without /api); unknown paths answer 404. Returns the calls made. */
export function fakeApi(routes: Record<string, Handler>): ApiCall[] {
  const calls: ApiCall[] = [];
  vi.stubGlobal("fetch", vi.fn(async (input: string, init?: RequestInit) => {
    const url = new URL(input, "http://raval.test");
    const path = url.pathname.replace(/^\/api/, "");
    const method = init?.method ?? "GET";
    const body = typeof init?.body === "string" ? JSON.parse(init.body) : undefined;
    calls.push({ method, path, query: url.searchParams, body });
    const handler = routes[`${method} ${path}`];
    const reply = (status: number, data: unknown) => ({ ok: status < 400, status, text: async () => JSON.stringify(data ?? null) });
    if (!handler) return reply(404, { status: 404, code: "not_found", title: "پیدا نشد." });
    const out = await handler(body, url.searchParams, init?.signal ?? undefined);
    return out instanceof FakeReply ? reply(out.status, out.data) : reply(200, out);
  }));
  return calls;
}

/** Renders routes at a path inside the app's providers. */
export async function renderRoutes(routes: RouteObject[], path: string, client: QueryClient = appQueryClient()) {
  setupDom();
  const router = createMemoryRouter(routes, { initialEntries: [path] });
  const div = document.createElement("div");
  document.body.appendChild(div);
  const root = createRoot(div);
  const page = { root, div };
  mounted.add(page);
  await act(async () => {
    root.render(
      <ConfigProvider direction="rtl">
        <AntApp>
          <QueryClientProvider client={client}>
            <RouterProvider router={router} />
          </QueryClientProvider>
        </AntApp>
      </ConfigProvider>,
    );
  });
  return {
    div, router, client,
    unmount: async () => {
      if (!mounted.delete(page)) return;
      await act(async () => root.unmount());
      div.remove();
    },
  };
}

/** Lets the page work (requests, effects, timers) until the check holds; fails after a while (generous: shared CI machines). */
export async function waitFor(check: () => boolean, what = "condition", ms = 8000) {
  const until = Date.now() + ms;
  while (!check()) {
    if (Date.now() > until) throw new Error(`timed out waiting for ${what}`);
    await act(async () => { await new Promise((r) => setTimeout(r, 10)); });
  }
}

/** Clicks inside act, so React applies what the click does before the test looks. */
export async function click(el: HTMLElement) {
  await act(async () => { el.click(); });
}

/** A button by its visible text (antd may put the text in an inner span). */
export function button(root: ParentNode, text: string): HTMLButtonElement {
  const b = [...root.querySelectorAll("button")].find((x) => x.textContent?.trim() === text);
  if (!b) throw new Error(`no button «${text}»`);
  return b as HTMLButtonElement;
}

/** Types into a React-controlled input or textarea the way a keystroke does. */
export function typeInto(el: HTMLInputElement | HTMLTextAreaElement, value: string) {
  const proto = el instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
  Object.getOwnPropertyDescriptor(proto, "value")!.set!.call(el, value);
  el.dispatchEvent(new Event("input", { bubbles: true }));
}
