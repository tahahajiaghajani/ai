import { useEffect } from "react";
import { HubConnection, HubConnectionBuilder, LogLevel } from "@microsoft/signalr";
import { isWeb } from "./edition";
import { listenToNews } from "./news";

type Handler = (data: any) => void;

let connection: HubConnection | null = null;
// after a connection that failed or ended, the next is tried no sooner than this (pages call ensure on every render)
let retryAt = 0;
const handlers = new Map<string, Set<Handler>>();

function ended(c: HubConnection) {
  if (connection !== c) return;
  connection = null;
  retryAt = Date.now() + 30_000;
}

function ensure() {
  // the web edition has no hub: its pages ask for the news (news.ts)
  if (isWeb()) return listenToNews(handlers);
  if (connection || Date.now() < retryAt) return;
  const c = new HubConnectionBuilder().withUrl("/hubs/live").withAutomaticReconnect([0, 2000, 5000, 10000, 30000]).configureLogging(LogLevel.Warning).build();
  connection = c;
  c.on("event", (e: { type: string; data: any }) => handlers.get(e.type)?.forEach((h) => h(e.data)));
  // closed for good (the server ends a connection whose session ended, and refuses it again): a page that listens later
  // connects anew, as the person who is signed in then
  c.onclose(() => ended(c));
  c.start().catch(() => {
    /* the app works without live updates; queries still poll */
    ended(c);
  });
}

/** Subscribe to a server push ("notifications.changed", "task.assigned", "job.progress", ...). In the web edition a handler
 *  that takes no argument is called once for all the pushes that come together (news.ts). */
export function useLiveEvent(type: string, handler: Handler) {
  useEffect(() => {
    let set = handlers.get(type);
    if (!set) handlers.set(type, (set = new Set()));
    set.add(handler);
    ensure();
    return () => {
      set!.delete(handler);
    };
  }, [type, handler]);
}
