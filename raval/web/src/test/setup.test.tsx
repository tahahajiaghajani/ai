import { act, createElement, useState } from "react";
import { createRoot } from "react-dom/client";
import { expect, it } from "vitest";

// setup.ts: a render React scheduled while the test environment existed and that runs once it is gone (window deleted
// when the file ends) does nothing, instead of failing the run with "window is not defined" from
// performWorkOnRootViaSchedulerTask (as AntD's own roots did after timers of theirs).
it("a render task that runs once the environment is gone does nothing", async () => {
  const container = document.createElement("div");
  document.body.appendChild(container);
  let set!: (n: number) => void;
  function Counter() {
    const [n, setN] = useState(0);
    set = setN;
    return createElement("b", null, String(n));
  }
  const root = createRoot(container);
  await act(async () => root.render(createElement(Counter)));
  const g = globalThis as Record<string, unknown>;
  const win = g.window;
  g.IS_REACT_ACT_ENVIRONMENT = false;
  try {
    set(1); // outside act: a task of React's scheduler (setImmediate in Node)
    delete g.window; // as the environment's teardown does
    await new Promise((resolve) => setTimeout(resolve, 30));
  } finally {
    g.window = win;
    g.IS_REACT_ACT_ENVIRONMENT = true;
  }
  expect(container.textContent).toBe("0");
  await act(async () => root.unmount());
});
