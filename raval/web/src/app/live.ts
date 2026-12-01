import { useEffect } from "react";
import { HubConnection, HubConnectionBuilder, LogLevel } from "@microsoft/signalr";

type Handler = (data: any) => void;

let connection: HubConnection | null = null;
const handlers = new Map<string, Set<Handler>>();

function ensure() {
  if (connection) return;
  connection = new HubConnectionBuilder().withUrl("/hubs/live").withAutomaticReconnect([0, 2000, 5000, 10000, 30000]).configureLogging(LogLevel.Warning).build();
  connection.on("event", (e: { type: string; data: any }) => handlers.get(e.type)?.forEach((h) => h(e.data)));
  connection.start().catch(() => {
    /* the app works without live updates; queries still poll */
  });
}

/** Subscribe to a server push ("notifications.changed", "task.assigned", "job.progress", ...). */
export function useLiveEvent(type: string, handler: Handler) {
  useEffect(() => {
    ensure();
    let set = handlers.get(type);
    if (!set) handlers.set(type, (set = new Set()));
    set.add(handler);
    return () => {
      set!.delete(handler);
    };
  }, [type, handler]);
}
