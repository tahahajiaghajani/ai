import "server-only";

/** Everything is read lazily: the build and the public pages work with no environment variable at all. */
export const env = {
  get databaseUrl(): string {
    return (process.env.DATABASE_URL || "").trim();
  },
  /** "" (decide from the URL) | "off" | "require" | "verify" */
  get databaseSsl(): string {
    return (process.env.DATABASE_SSL || "").trim().toLowerCase();
  },
  get databaseCa(): string {
    return (process.env.DATABASE_CA || "").replace(/\\n/g, "\n").trim();
  },
  get adminPassword(): string {
    return process.env.ADMIN_PASSWORD || "";
  },
  /** signs the admin session and seals the bot tokens; falls back to the admin password */
  get appSecret(): string {
    return process.env.APP_SECRET || process.env.ADMIN_PASSWORD || "";
  },
  get siteUrl(): string {
    const v = (process.env.SITE_URL || "").trim().replace(/\/+$/, "");
    if (v) return /^https?:\/\//.test(v) ? v : `https://${v}`;
    const vercel = process.env.VERCEL_PROJECT_PRODUCTION_URL || process.env.VERCEL_URL;
    return vercel ? `https://${vercel}` : "http://localhost:3000";
  },
  get storage(): "db" | "fs" {
    return (process.env.STORAGE || "").trim().toLowerCase() === "fs" ? "fs" : "db";
  },
  get mediaDir(): string {
    return (process.env.MEDIA_DIR || "").trim() || "./.media";
  },
  get proxyHeader(): string {
    return (process.env.TRUSTED_PROXY_HEADER || "").trim().toLowerCase();
  },
  get cronSecret(): string {
    return process.env.CRON_SECRET || "";
  },
};
