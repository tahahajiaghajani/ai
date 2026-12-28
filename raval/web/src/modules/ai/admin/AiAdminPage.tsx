import { useState } from "react";
import { Button, Tabs } from "antd";
import { ReloadOutlined } from "@ant-design/icons";
import { useQueryClient } from "@tanstack/react-query";
import { PageHeader } from "@/components/PageHeader";
import { ModelsTab } from "./ModelsTab";
import { ProvidersTab } from "./ProvidersTab";
import { QueueTab } from "./QueueTab";
import { SettingsTab } from "./SettingsTab";
import { StatusTab } from "./StatusTab";
import { UsageTab } from "./UsageTab";

/** «هوش مصنوعی»: runtime and hardware, models, providers, live queue, usage and settings (ManageAi). */
export function AiAdminPage() {
  const qc = useQueryClient();
  const [tab, setTab] = useState(() => new URLSearchParams(location.search).get("tab") ?? "status");
  return (
    <div className="page">
      <PageHeader
        title="هوش مصنوعی"
        actions={<Button icon={<ReloadOutlined />} onClick={() => qc.invalidateQueries({ predicate: (q) => String(q.queryKey[0]).startsWith("ai-") })}>به‌روزرسانی</Button>}
      />
      <Tabs
        activeKey={tab}
        onChange={(k) => {
          setTab(k);
          history.replaceState(null, "", `?tab=${k}`);
        }}
        destroyOnHidden
        items={[
          { key: "status", label: "وضعیت و سخت‌افزار", children: <StatusTab /> },
          { key: "models", label: "مدل‌ها", children: <ModelsTab /> },
          { key: "providers", label: "سرویس‌های مدل", children: <ProvidersTab /> },
          { key: "queue", label: "صف زنده", children: <QueueTab /> },
          { key: "usage", label: "مصرف", children: <UsageTab /> },
          { key: "settings", label: "تنظیمات", children: <SettingsTab /> },
        ]}
      />
    </div>
  );
}
