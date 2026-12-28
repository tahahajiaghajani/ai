import { useCallback, useEffect, useRef, useState } from "react";
import { ApiError, errorMessage, streamSse } from "@/app/api";
import type { AiFinalEvent, AiQueueEvent, AiStreamError, AiStreamEvent } from "./types";

export type AiStreamStatus = "idle" | "waiting" | "streaming" | "done" | "error" | "cancelled";

export interface AiStreamState {
  status: AiStreamStatus;
  /** the answer so far */
  text: string;
  /** last queue event while waiting (position, ETA, loading/paused) */
  queue?: AiQueueEvent;
  final?: AiFinalEvent;
  error?: AiStreamError;
}

export interface AiStreamHandlers {
  onDelta?: (chunk: string, text: string) => void;
  onFinal?: (final: AiFinalEvent, text: string) => void;
  onError?: (error: AiStreamError) => void;
  /** every raw event (modules with extra event types) */
  onEvent?: (e: any) => void;
}

const idle: AiStreamState = { status: "idle", text: "" };

/**
 * Streams an AI answer from a server-sent-events endpoint (`/api/ai/chat` or another module's endpoint with the
 * same events). Text is batched per animation frame. Leaving the page or calling `cancel` aborts the request,
 * and the server then drops the call from its queue or stops the model.
 */
export function useAiStream() {
  const [state, setState] = useState<AiStreamState>(idle);
  const ctrl = useRef<AbortController | null>(null);
  const buffer = useRef("");
  const frame = useRef<number | null>(null);
  // the current call: a call that reset() or a newer start() replaced keeps its own result but no longer writes state
  const run = useRef(0);

  const flush = useCallback(() => {
    frame.current = null;
    const text = buffer.current;
    setState((s) => (s.text === text ? s : { ...s, text, status: s.status === "waiting" ? "streaming" : s.status }));
  }, []);

  const stopFrame = () => {
    if (frame.current !== null) cancelAnimationFrame(frame.current);
    frame.current = null;
  };

  const start = useCallback(
    async (path: string, body: unknown, handlers?: AiStreamHandlers): Promise<AiStreamState> => {
      ctrl.current?.abort();
      const id = ++run.current;
      const current = () => run.current === id;
      const ac = new AbortController();
      ctrl.current = ac;
      stopFrame();
      buffer.current = "";
      let text = "";
      let result: AiStreamState = { status: "waiting", text };
      setState(result);
      const update = (patch: Partial<AiStreamState>) => {
        result = { ...result, ...patch, text };
        if (current()) setState(result);
      };
      try {
        await streamSse(
          path,
          body,
          (e: AiStreamEvent) => {
            if (ac.signal.aborted) return;
            handlers?.onEvent?.(e);
            switch (e.type) {
              case "queue":
                update({ queue: e, status: e.state === "running" ? (text ? "streaming" : "waiting") : "waiting" });
                break;
              case "delta":
                text += e.text;
                result = { ...result, status: "streaming", text };
                handlers?.onDelta?.(e.text, text);
                if (current()) {
                  buffer.current = text;
                  if (frame.current === null) frame.current = requestAnimationFrame(flush);
                }
                break;
              case "final":
                update({ status: "done", final: e });
                handlers?.onFinal?.(e, text);
                break;
              case "error":
                update({ status: "error", error: { title: e.title, code: e.code, status: e.status, retryAfter: e.retryAfter } });
                handlers?.onError?.(result.error!);
                break;
            }
          },
          ac.signal,
        );
        if (result.status === "waiting" || result.status === "streaming") update({ status: "done" });
      } catch (e) {
        if (ac.signal.aborted) {
          update({ status: "cancelled" });
        } else {
          const error: AiStreamError =
            e instanceof ApiError ? { title: e.message, code: e.code, status: e.status, retryAfter: e.extra?.retryAfter } : { title: errorMessage(e) };
          update({ status: "error", error });
          handlers?.onError?.(error);
        }
      } finally {
        if (current()) stopFrame();
        if (ctrl.current === ac) ctrl.current = null;
      }
      return result;
    },
    [flush],
  );

  const cancel = useCallback(() => ctrl.current?.abort(), []);

  const reset = useCallback(() => {
    run.current++;
    ctrl.current?.abort();
    ctrl.current = null;
    stopFrame();
    buffer.current = "";
    setState(idle);
  }, []);

  // leaving the page cancels the call
  useEffect(() => () => ctrl.current?.abort(), []);

  return { ...state, busy: state.status === "waiting" || state.status === "streaming", start, cancel, reset };
}

export type AiStream = ReturnType<typeof useAiStream>;
