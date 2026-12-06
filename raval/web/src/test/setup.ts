// Runs before every test file (vite.config.ts → test.setupFiles).
//
// AntD's static message, notification and Modal.confirm render through their own React roots. A message closes itself
// with a timer (3 s) and a dialog with an animation that jsdom never ends (AntD finishes it with a deadline timer). When
// such a timer fires after the test file's environment is gone, React fails with "window is not defined": an unhandled
// error that fails the whole run although every test passed.
import { createRequire } from "node:module";
import { afterAll, afterEach, vi } from "vitest";

// React runs a root's work in tasks of its scheduler (setImmediate in Node), and a task begins by reading window.event.
// A task of a root still mounted when the environment is torn down — one of AntD's own roots (a static message or
// dialog, the click wave) that a timer woke, which the hooks below cannot reach — would then fail the run. Such a task
// does nothing once the environment is gone: no test can see it. react-dom takes the scheduler's functions when it
// loads, after this file, and the scheduler is one module (the same instance for react-dom's require and this one).
if (typeof window !== "undefined") {
  type Task = (didTimeout: boolean) => unknown;
  const scheduler = createRequire(import.meta.url)("scheduler") as { unstable_scheduleCallback: (priority: number, task: Task, options?: unknown) => unknown };
  const schedule = scheduler.unstable_scheduleCallback;
  // a task that yields returns its continuation, which the scheduler runs as it is: guarded too
  const guard = (task: Task): Task => (didTimeout) => {
    if (typeof window === "undefined") return null;
    const next = task(didTimeout);
    return typeof next === "function" ? guard(next as Task) : next;
  };
  scheduler.unstable_scheduleCallback = (priority, task, options) => schedule(priority, guard(task), options);
}

// Messages and notifications stay until closed, so their timers never outlive a test (no test reads them). The factory
// runs only in files that load antd.
vi.mock("antd", async (importOriginal) => {
  const antd = await importOriginal<typeof import("antd")>();
  antd.message.config({ duration: 0 });
  antd.notification.config({ duration: 0 });
  return antd;
});

// React roots a test made (react-dom/client from test code) and left mounted — a page whose data arrives late, a test that
// failed before its own unmount — are unmounted when the file ends, while its DOM still exists: React work of theirs
// running after the environment is gone fails the same way.
const roots = vi.hoisted(() => new Set<{ unmount(): void }>());
vi.mock("react-dom/client", async (importOriginal) => {
  const client = await importOriginal<typeof import("react-dom/client")>();
  const track = <R extends { unmount(): void }>(root: R): R => {
    roots.add(root);
    const unmount = root.unmount.bind(root);
    root.unmount = () => {
      roots.delete(root);
      unmount();
    };
    return root;
  };
  const createRoot: typeof client.createRoot = (...args) => track(client.createRoot(...args));
  const hydrateRoot: typeof client.hydrateRoot = (...args) => track(client.hydrateRoot(...args));
  return { ...client, createRoot, hydrateRoot, default: { ...client, createRoot, hydrateRoot } };
});

const tick = (ms: number) => new Promise((r) => setTimeout(r, ms));
const STATIC = ".ant-modal-root, .ant-message, .ant-notification";
let usedStatic = false;
let lastChange = 0;

// Whether AntD's static message, notification or a dialog showed up at any time in the file, and when the page last
// changed: seen as it happens, since a describe block's own afterEach runs before this file's hooks and often empties
// document.body first.
if (typeof document !== "undefined" && typeof MutationObserver !== "undefined") {
  new MutationObserver((records) => {
    lastChange = Date.now();
    if (usedStatic) return;
    for (const r of records)
      for (const n of r.addedNodes)
        if (n instanceof Element && (n.matches(STATIC) || n.querySelector(STATIC) !== null)) usedStatic = true;
  }).observe(document, { childList: true, subtree: true, attributes: true });
}

afterEach(async () => {
  if (typeof document === "undefined" || !document.querySelector(".ant-modal-confirm")) return;
  const { Modal } = await import("antd");
  Modal.destroyAll(); // a confirm dialog still open: close it and wait while the DOM still exists
  for (let waited = 0; waited < 5000 && document.querySelector(".ant-modal-confirm"); waited += 20) await tick(20);
});

// The roots still mounted are unmounted inside act, so their last effects run now. After AntD's static messages or
// dialogs, the dialogs still open are closed and the file waits until the page has been quiet for 300 ms (at most 5 s):
// their closing animations and the renders that end them are done while the DOM exists, however slow the machine.
afterAll(async () => {
  if (typeof document === "undefined") return;
  if (roots.size > 0) {
    const { act } = await import("react");
    for (const root of [...roots]) await act(async () => root.unmount());
  }
  if (!usedStatic) return;
  const { Modal } = await import("antd");
  Modal.destroyAll();
  const start = Date.now();
  do await tick(50);
  while (Date.now() - start < 5000 && Date.now() - lastChange < 300);
});
