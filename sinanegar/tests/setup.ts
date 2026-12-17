import { vi } from "vitest";

/**
 * The server modules are tested outside the Next.js runtime: the request's cookie jar is a Map the tests can
 * read and fill, a redirect is an error that carries its target, and the data cache is a plain function call.
 */
process.env.ADMIN_PASSWORD = "test-admin-password";
process.env.APP_SECRET = "test-app-secret-0123456789-abcdefghijkl";

type Jar = Map<string, string>;
const g = globalThis as unknown as { __jar?: Jar; __headers?: Headers };
g.__jar ??= new Map();
g.__headers ??= new Headers();

vi.mock("next/headers", () => ({
  cookies: async () => {
    const jar = (globalThis as unknown as { __jar: Jar }).__jar;
    return {
      get: (k: string) => (jar.has(k) ? { name: k, value: jar.get(k)! } : undefined),
      set: (k: string, v: string) => void jar.set(k, v),
      delete: (k: string) => void jar.delete(k),
    };
  },
  headers: async () => (globalThis as unknown as { __headers: Headers }).__headers,
}));

vi.mock("next/navigation", () => ({
  redirect: (to: string) => {
    throw new Error(`REDIRECT ${to}`);
  },
  notFound: () => {
    throw new Error("NOT_FOUND");
  },
}));

vi.mock("next/cache", () => ({
  unstable_cache: <T extends (...a: never[]) => unknown>(fn: T) => fn,
  revalidateTag: () => undefined,
  updateTag: () => undefined,
  refresh: () => undefined,
}));
