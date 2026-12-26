/**
 * The assistant's conversation of this browser tab (sessionStorage, so it survives a reload), kept per person: a
 * conversation is only ever read back by the person who had it, and loading it removes everyone else's (a shared
 * branch workstation: the next person never sees or sends the previous one's conversation). Signing out clears the
 * tab's session storage (app/auth.tsx).
 */
const PREFIX = "raval.ai.assistant";
const MAX_TURNS = 40;

export const assistantKey = (userId: string) => `${PREFIX}:${userId}`;

function session(): Storage | null {
  try {
    return typeof sessionStorage === "undefined" ? null : sessionStorage;
  } catch {
    return null; // storage blocked
  }
}

export function loadConversation<T>(userId: string, storage: Storage | null = session()): T[] {
  if (!storage) return [];
  try {
    const mine = assistantKey(userId);
    for (let i = storage.length - 1; i >= 0; i--) {
      const key = storage.key(i);
      // other people's conversations, and the one key every person shared in earlier versions
      if (key && key !== mine && (key === PREFIX || key.startsWith(PREFIX + ":"))) storage.removeItem(key);
    }
    const turns: unknown = JSON.parse(storage.getItem(mine) ?? "[]");
    return Array.isArray(turns) ? (turns as T[]) : [];
  } catch {
    return [];
  }
}

export function saveConversation<T>(userId: string, turns: T[], storage: Storage | null = session()): void {
  try {
    if (turns.length === 0) storage?.removeItem(assistantKey(userId));
    else storage?.setItem(assistantKey(userId), JSON.stringify(turns.slice(-MAX_TURNS)));
  } catch {
    /* private mode or full storage */
  }
}
