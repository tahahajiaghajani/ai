import type { NextConfig } from "next";
import path from "node:path";

// This app lives in a sub-folder of a repository that has its own lockfile: pin the root.
const root = path.resolve(__dirname);

const securityHeaders = [
  { key: "X-Content-Type-Options", value: "nosniff" },
  { key: "Referrer-Policy", value: "strict-origin-when-cross-origin" },
  { key: "X-Frame-Options", value: "SAMEORIGIN" },
  { key: "Permissions-Policy", value: "camera=(), microphone=(), geolocation=()" },
  // HTTPS only from the first visit on (Vercel adds it too; a self-hosted copy needs it from here)
  { key: "Strict-Transport-Security", value: "max-age=31536000" },
];

// no plugins, no <base> tricks, not framed by other sites, forms post only here (scripts stay as they are: the
// static pages carry one small inline boot script). Not sent with the files themselves (/media, /api/part): a
// PDF there is shown by the browser's own viewer, which «object-src 'none'» would stop in some browsers.
const pagePolicy = [{ key: "Content-Security-Policy", value: "object-src 'none'; base-uri 'self'; frame-ancestors 'self'; form-action 'self'" }];

const nextConfig: NextConfig = {
  poweredByHeader: false,
  // also runnable as a plain Node server (an Iranian host: Liara, a VPS, …); Vercel ignores it
  output: "standalone",
  turbopack: { root },
  outputFileTracingRoot: root,
  reactStrictMode: true,
  experimental: {
    globalNotFound: true,
    // a collaboration request may carry one attachment (4 MB at most, refused with a sentence by the action; Vercel's
    // own ceiling is 4.5 MB). The body may be larger than that so a plain post (no JavaScript) of a 5–10 MB file is
    // still answered at the field instead of with a bare error; the large files of digital works never pass
    // through an action — the browser sends them straight to the vault
    serverActions: { bodySizeLimit: "10mb" },
  },
  async headers() {
    return [
      { source: "/:path*", headers: securityHeaders },
      { source: "/((?!media/|api/part/|admin/files/).*)", headers: pagePolicy },
      // the faces: a changed font gets a new file name (….v2.woff2)
      { source: "/fonts/:path*", headers: [{ key: "Cache-Control", value: "public, max-age=31536000, immutable" }] },
      // the brand's own photographs: a changed picture gets a new file name
      { source: "/photos/:path*", headers: [{ key: "Cache-Control", value: "public, max-age=2592000, stale-while-revalidate=31536000" }] },
      // the logo files keep their names when redrawn: a day in the browser, then revalidated
      { source: "/brand/:path*", headers: [{ key: "Cache-Control", value: "public, max-age=86400, stale-while-revalidate=604800" }] },
      // the panel is never indexed or kept by shared caches
      { source: "/admin/:path*", headers: [{ key: "X-Robots-Tag", value: "noindex, nofollow" }, { key: "Cache-Control", value: "private, no-store" }] },
    ];
  },
};

export default nextConfig;
