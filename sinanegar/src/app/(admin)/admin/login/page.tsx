import type { Metadata } from "next";
import { redirect } from "next/navigation";
import { adminConfigured, isAdmin } from "@/lib/admin-auth";
import { LoginForm } from "@/components/admin/login-form";
import { Notice } from "@/components/admin/ui";

export const metadata: Metadata = { title: "ورود" };

/** The door of the panel. It stays shut — and says how to open it — until a password is configured on the host. */
export default async function LoginPage() {
  if (await isAdmin()) redirect("/admin");
  return (
    <main className="ad-login">
      <div className="ad-login-sheet">
        <div className="ad-login-brand">
          <img src="/brand/logo.svg" alt="" width={100} height={97} />
          <h1>پنل مدیریت سینانگار</h1>
        </div>
        {adminConfigured() ? (
          <LoginForm />
        ) : (
          <Notice tone="warn" title="گذرواژۀ مدیریت هنوز تعیین نشده است">
            پنل تا آن زمان بسته می‌ماند. در تنظیمات میزبان سایت (Environment Variables) متغیر <code>ADMIN_PASSWORD</code> را با گذرواژه‌ای دست‌کم ده‌نویسه‌ای بگذارید و سایت را دوباره مستقر کنید؛ سپس همین صفحه فرم ورود را نشان می‌دهد.
          </Notice>
        )}
        <p className="ad-login-foot">
          <a href="/" className="ad-link">
            بازگشت به سایت
          </a>
        </p>
      </div>
    </main>
  );
}
