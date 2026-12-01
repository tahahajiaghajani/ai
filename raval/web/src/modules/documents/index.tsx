// Documents & RAG: libraries in each workspace («اسناد»), library and document pages, and «پرسش از اسناد».
import { MessageOutlined } from "@ant-design/icons";
import type { RavalModule } from "@/app/modules";
import { AskPage } from "./AskPage";
import { DocumentPage } from "./DocumentPage";
import { LibrariesTab } from "./Libraries";
import { LibraryPage } from "./LibraryPage";

export default {
  id: "documents",
  nav: [{ key: "ask-documents", label: "پرسش از اسناد", path: "/ask", group: "insights", icon: <MessageOutlined />, order: 20 }],
  routes: [
    { path: "libraries/:id", element: <LibraryPage /> },
    { path: "documents/:id", element: <DocumentPage /> },
    { path: "ask", element: <AskPage /> },
    { path: "ask/:conversationId", element: <AskPage /> },
  ],
  workspaceTabs: [{ key: "documents", label: "اسناد", order: 30, render: (ws) => <LibrariesTab ws={ws} /> }],
} satisfies RavalModule;
