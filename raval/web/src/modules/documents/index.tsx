// Documents & RAG: libraries in each workspace («اسناد») and all of them in «کار من», library and document pages, and «پرسش از اسناد».
import { FileTextOutlined, MessageOutlined } from "@ant-design/icons";
import type { RavalModule } from "@/app/modules";
import { AllLibrariesPage } from "./AllLibraries";
import { AskPage } from "./AskPage";
import { DocumentPage } from "./DocumentPage";
import { LibrariesTab } from "./Libraries";
import { LibraryPage } from "./LibraryPage";

export default {
  id: "documents",
  nav: [
    { key: "libraries", label: "اسناد", path: "/libraries", group: "work", icon: <FileTextOutlined />, order: 60 },
    { key: "ask-documents", label: "پرسش از اسناد", path: "/ask", group: "insights", icon: <MessageOutlined />, order: 20 },
  ],
  routes: [
    { path: "libraries", element: <AllLibrariesPage /> },
    { path: "libraries/:id", element: <LibraryPage /> },
    { path: "documents/:id", element: <DocumentPage /> },
    { path: "ask", element: <AskPage /> },
    { path: "ask/:conversationId", element: <AskPage /> },
  ],
  workspaceTabs: [{ key: "documents", label: "اسناد", order: 30, render: (ws) => <LibrariesTab ws={ws} /> }],
} satisfies RavalModule;
