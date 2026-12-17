import "server-only";

export const SECRET_MIN = 32;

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
  /**
   * Signs the members' sessions. There is no stand-in for it: were the admin password used instead, every
   * member's cookie would be a way to test guesses of that password at leisure. A value shorter than
   * `SECRET_MIN` characters counts as absent (membership then stays closed and the system page says why).
   */
  get appSecret(): string {
    const v = (process.env.APP_SECRET || "").trim();
    return v.length >= SECRET_MIN ? v : "";
  },
  /** true when APP_SECRET is written but too short to be used */
  get appSecretShort(): boolean {
    const v = (process.env.APP_SECRET || "").trim();
    return v.length > 0 && v.length < SECRET_MIN;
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
  /**
   * Where the large private files of digital works live (audio, PDF, EPUB): "supabase" (Supabase Storage),
   * "s3" (any S3-compatible bucket) or "local" (the storage above; small files only). Empty = decided from what is set.
   */
  get vault(): string {
    return (process.env.VAULT || "").trim().toLowerCase();
  },
  get vaultBucket(): string {
    return (process.env.VAULT_BUCKET || "").trim() || "sinanegar-vault";
  },
  /** ceiling of one uploaded file in megabytes (0 = the driver's own default) */
  get vaultMaxMb(): number {
    const n = Number(process.env.VAULT_MAX_MB || 0);
    return Number.isFinite(n) && n > 0 ? Math.min(n, 5000) : 0;
  },
  get supabaseUrl(): string {
    return (process.env.SUPABASE_URL || "").trim().replace(/\/+$/, "");
  },
  get supabaseKey(): string {
    return (process.env.SUPABASE_SERVICE_ROLE_KEY || "").trim();
  },
  get s3(): { endpoint: string; region: string; bucket: string; accessKey: string; secretKey: string; pathStyle: boolean } {
    return {
      endpoint: (process.env.S3_ENDPOINT || "").trim().replace(/\/+$/, ""),
      region: (process.env.S3_REGION || "").trim() || "us-east-1",
      bucket: (process.env.S3_BUCKET || "").trim(),
      accessKey: (process.env.S3_ACCESS_KEY_ID || "").trim(),
      secretKey: (process.env.S3_SECRET_ACCESS_KEY || "").trim(),
      pathStyle: (process.env.S3_PATH_STYLE || "").trim().toLowerCase() !== "off",
    };
  },
  get proxyHeader(): string {
    return (process.env.TRUSTED_PROXY_HEADER || "").trim().toLowerCase();
  },
  get cronSecret(): string {
    return process.env.CRON_SECRET || "";
  },
};
