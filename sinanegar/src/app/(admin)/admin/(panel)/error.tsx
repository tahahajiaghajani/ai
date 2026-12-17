"use client";

import { Notice, Page } from "@/components/admin/ui";

/** A page of the panel failed (most often: the database did not answer). The shell stays; the page offers to try again. */
export default function PanelError({ error, retry }: { error: Error & { digest?: string }; retry: () => void }) {
  return (
    <Page title="این صفحه باز نشد" narrow>
      <Notice tone="warn" title="خطایی رخ داد" live>
        بیشتر وقت‌ها پایگاه‌داده برای لحظه‌ای پاسخ نداده است. چند لحظۀ دیگر دوباره بیازمایید؛ اگر ادامه داشت، «وضعیت سامانه» را ببینید.
        {error.digest ? (
          <>
            {" "}
            شناسۀ خطا: <code>{error.digest}</code>
          </>
        ) : null}
      </Notice>
      <p className="ad-actions" style={{ marginBlockStart: "1rem" }}>
        <button type="button" className="ad-btn" onClick={() => retry()}>
          تلاش دوباره
        </button>
        <a href="/admin" className="ad-btn ad-btn-line">
          پیشخوان
        </a>
      </p>
    </Page>
  );
}
