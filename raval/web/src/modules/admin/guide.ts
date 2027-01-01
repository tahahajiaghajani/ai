/** Where a part of the web edition's setup guide is (pages/SetupGuide.tsx), for links from the pages it explains. The
 *  anchors are in the guide's text, docs/SETUP_WEB_FA.md. */
export const guidePath = (section: "supabase" | "vercel" | "google" | "timer" | "backup" | "domain"): string => `/admin/setup-guide#${section}`;
