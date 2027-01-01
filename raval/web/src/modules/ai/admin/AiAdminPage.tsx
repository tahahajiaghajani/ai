import { useState } from "react";
import { Button, Tabs } from "antd";
import { ReloadOutlined } from "@ant-design/icons";
import { useQueryClient } from "@tanstack/react-query";
import { isWeb } from "@/app/edition";
import { PageHeader } from "@/components/PageHeader";
import { GoogleTab } from "./GoogleTab";
import { ModelsTab } from "./ModelsTab";
import { ProvidersTab } from "./ProvidersTab";
import { QueueTab } from "./QueueTab";
import { SettingsTab } from "./SettingsTab";
import { StatusTab } from "./StatusTab";
import { UsageTab } from "./UsageTab";

/**
 * «هوش مصنوعی»: runtime and hardware, models, providers, live queue, usage and settings (ManageAi). The web edition runs no
 * model of its own: it begins with the connection to Google AI Studio instead.
 */
export function AiAdminPage() {
  const qc = useQueryClient();
  const web = isWeb();
  const [tab, setTab] = useState(() => new URLSearchParams(location.search).get("tab") ?? (web ? "google" : "status"));
  const open = (k: string) => {
    setTab(k);
    history.replaceState(null, "", `?tab=${k}`);
  };
  return (
    <div className="page">
      <PageHeader
        title="هوش مصنوعی"
        actions={<Button icon={<ReloadOutlined />} onClick={() => qc.invalidateQueries({ predicate: (q) => String(q.queryKey[0]).startsWith("ai-") })}>به‌روزرسانی</Button>}
      />
      <Tabs
        activeKey={tab}
        onChange={open}
        destroyOnHidden
        items={[
          ...(web ? [{ key: "google", label: "Google AI Studio", children: <GoogleTab /> }] : []),
          { key: "status", label: web ? "وضعیت" : "وضعیت و سخت‌افزار", children: <StatusTab /> },
          ...(web ? [] : [{ key: "models", label: "مدل‌ها", children: <ModelsTab /> }]),
          { key: "providers", label: "سرویس‌های مدل", children: <ProvidersTab onGoogle={web ? () => open("google") : undefined} /> },
          { key: "queue", label: "صف زنده", children: <QueueTab /> },
          { key: "usage", label: "مصرف", children: <UsageTab /> },
          { key: "settings", label: "تنظیمات", children: <SettingsTab /> },
        ]}
      />
    </div>
  );
}
