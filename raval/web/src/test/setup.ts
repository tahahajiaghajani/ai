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

// What AntD still finishes on its own (closing animations, the click wave) runs within about half a second.
afterAll(async () => {
  if (usedStatic) await tick(1000);
});
