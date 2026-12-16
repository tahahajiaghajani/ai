import Link from "next/link";
import { Empty, Page } from "@/components/admin/ui";

/** notFound() inside the panel: a row that was deleted, an address that names no section. */
export default function PanelNotFound() {
  return (
    <Page title="این صفحه پیدا نشد" narrow>
      <Empty
        title="چیزی به این نشانی در پنل نیست."
        action={
          <Link href="/admin" className="ad-btn ad-btn-line">
            بازگشت به پیشخوان
          </Link>
        }
      >
        شاید ردیفی که می‌جویید پاک شده باشد، یا این بخش هنوز ساخته نشده است.
      </Empty>
    </Page>
  );
}
