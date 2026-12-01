// «اسناد» in «کار من»: every library the person may open, also those shared with them on their own (whose workspace
// they cannot open, so the workspace tab never shows them).
import { Alert, Empty, Spin, Table } from "antd";
import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router";
import { api, errorMessage } from "@/app/api";
import { PageHeader } from "@/components/PageHeader";
import { faNum } from "@/lib/persian";
import type { Library } from "./types";

export function AllLibrariesPage() {
  const libs = useQuery({ queryKey: ["libraries", "all"], queryFn: () => api.get<Library[]>("/libraries") });
  return (
    <div className="page">
      <PageHeader title="کتابخانه‌های اسناد" />
      {libs.isLoading ? <Spin /> : libs.error ? <Alert type="error" title={errorMessage(libs.error)} /> : (libs.data ?? []).length === 0 ? (
        <Empty description="کتابخانه‌ای در دسترس شما نیست" />
      ) : (
        <Table size="small" rowKey="id" dataSource={libs.data} pagination={false} scroll={{ x: true }}
          columns={[
            { title: "کتابخانه", render: (_, l: Library) => <Link to={`/libraries/${l.id}`}>{l.name}</Link> },
            { title: "فضای کاری", render: (_, l: Library) => (l.workspace ? <Link to={`/workspaces/${l.workspace.id}`}>{l.workspace.name}</Link> : <span className="muted">—</span>) },
            { title: "سند", render: (_, l: Library) => faNum(l.documents ?? 0) },
          ]} />
      )}
    </div>
  );
}
