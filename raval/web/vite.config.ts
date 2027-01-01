import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import path from "node:path";

// The build lands in ../server/src/Raval.Server/wwwroot-build (copied into the server's wwwroot by the
// packaging scripts). Dev: `npm run dev` proxies /api and /hubs to the server on :5080.
export default defineConfig({
  plugins: [react()],
  resolve: { alias: { "@": path.resolve(__dirname, "src") } },
  base: "/",
  // inline (no plugins): otherwise Vite searches the parent folders for a postcss.config.*, and on Windows the search
  // does not stop at this project (D:/… vs D:\… paths) — it reaches the repository root and loads Task Flow's
  // Tailwind config, which fails the build
  css: { postcss: { plugins: [] } },
  build: {
    outDir: "dist",
    emptyOutDir: true,
    chunkSizeWarningLimit: 3000,
    rollupOptions: {
      output: {
        manualChunks(id: string) {
          if (id.includes("node_modules/echarts") || id.includes("node_modules/zrender")) return "charts";
          if (id.includes("node_modules/bpmn-js") || id.includes("node_modules/diagram-js") || id.includes("node_modules/bpmn-moddle")) return "bpmn";
          if (id.includes("node_modules/antd") || id.includes("node_modules/@ant-design") || id.includes("node_modules/rc-")) return "antd";
          return undefined;
        },
      },
    },
  },
  server: {
    port: 5173,
    // what is read as text from outside this folder: the setup guide (and, in its test, the server's messages)
    fs: { allow: [".", "../docs", "../server/src", "../server/tests"] },
    proxy: {
      "/api": "http://127.0.0.1:5080",
      "/hubs": { target: "http://127.0.0.1:5080", ws: true },
    },
  },
  test: {
    environment: "jsdom",
    include: ["tests/**/*.test.ts", "tests/**/*.test.tsx", "src/**/*.test.ts", "src/**/*.test.tsx"],
    // keeps AntD's static messages and dialogs from running React work after a test file ends (see the file)
    setupFiles: ["src/test/setup.ts"],
    sequence: { hooks: "list" },
    // shared CI machines are slow at times: a page test that renders AntD and waits for effects needs headroom
    testTimeout: 20_000,
  },
} as any);
