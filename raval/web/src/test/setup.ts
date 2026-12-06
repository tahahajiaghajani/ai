// Runs before every test file (vite.config.ts → test.setupFiles).
//
// AntD's static message, notification and Modal.confirm render through their own React roots. A message closes itself
// with a timer (3 s) and a dialog with an animation that jsdom never ends (AntD finishes it with a deadline timer). When
// such a timer fires after the test file's environment is gone, React fails with "window is not defined": an unhandled
// error that fails the whole run although every test passed.
import { afterAll, afterEach, vi } from "vitest";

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
let usedStatic = false;

// test.sequence.hooks = "list" runs this before the file's own afterEach, which often empties document.body.
afterEach(async () => {
  if (typeof document === "undefined") return;
  if (document.querySelector(".ant-modal-root, .ant-message, .ant-notification")) usedStatic = true;
  if (!document.querySelector(".ant-modal-confirm")) return;
  const { Modal } = await import("antd");
  Modal.destroyAll(); // a confirm dialog still open: close it and wait while the DOM still exists
  for (let waited = 0; waited < 5000 && document.querySelector(".ant-modal-confirm"); waited += 20) await tick(20);
});

// The roots still mounted, unmounted inside act so their last effects run now; then what AntD still finishes on its own
// (closing animations, the click wave) runs within about half a second.
afterAll(async () => {
  if (roots.size > 0 && typeof document !== "undefined") {
    const { act } = await import("react");
    for (const root of [...roots]) await act(async () => root.unmount());
  }
  if (usedStatic) await tick(1000);
});
