import { RobotOutlined, ThunderboltOutlined } from "@ant-design/icons";
import type { RavalModule } from "@/app/modules";
import { AiAdminPage } from "./admin/AiAdminPage";
import { AssistantPage } from "./AssistantPage";

/**
 * AI platform: the administration page «هوش مصنوعی» (runtime, models, providers, live queue, usage, settings) and
 * the general assistant. Other modules import `AiStreamView` / `useAiStream` from "@/modules/ai/AiStreamView" for
 * their own streamed answers.
 */
export default {
  id: "ai",
  nav: [
    { key: "assistant", label: "دستیار هوشمند", path: "/assistant", group: "insights", icon: <RobotOutlined />, order: 10 },
    { key: "ai-admin", label: "هوش مصنوعی", path: "/admin/ai", group: "admin", icon: <ThunderboltOutlined />, order: 60, anyPermission: ["manage_ai"] },
  ],
  routes: [
    { path: "assistant", element: <AssistantPage /> },
    { path: "admin/ai", element: <AiAdminPage /> },
  ],
} satisfies RavalModule;
