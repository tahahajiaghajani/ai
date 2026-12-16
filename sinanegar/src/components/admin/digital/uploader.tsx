"use client";

import { useEffect, useRef, useState, type DragEvent } from "react";
import { PART_ACCEPT, partKindOf } from "@/lib/part-types";
import { faNum } from "@/lib/i18n";
import { toast, useUnsaved } from "@/components/admin/client";
import { ClipIcon } from "@/components/admin/ui";
import { refusal, sendPart } from "@/components/admin/digital/upload";
import { PART_MARK, sizeFa, titleOf } from "@/components/admin/digital/words";

const ACCEPT = `${PART_ACCEPT.audio},${PART_ACCEPT.file}`;

type Entry = { uid: number; file: File; title: string; state: "wait" | "up" | "done" | "bad" | "stopped"; p: number; note: string };
let seq = 0;

const percent = (p: number) => `${faNum(Math.round(p * 100))}٪`;

/** the thin bar of a file on its way */
export function Bar({ p, label }: { p: number; label: string }) {
  return <span className="ad-file-bar" role="progressbar" aria-label={label} aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(p * 100)} style={{ "--p": p } as React.CSSProperties} />;
}

/**
 * «بارگذاری پرونده»: the files the manager picks (or drops) line up, each with a title suggested from its name,
 * and go up one after another — every finished file is a new part at the end of the work, in the order of the
 * queue (an audio book's chapters, picked together, by their names). A file that is not accepted or is larger
 * than the store takes is refused here, before a byte is sent.
 */
export function Uploader({ itemId, limit }: { itemId: string; limit: number }) {
  const [list, setList] = useState<Entry[]>([]);
  const [running, setRunning] = useState(false);
  const [over, setOver] = useState(false);
  const [said, setSaid] = useState("");
  const all = useRef<Entry[]>([]);
  const busy = useRef(false);
  const abort = useRef<AbortController | null>(null);
  const input = useRef<HTMLInputElement>(null);
  useUnsaved(running);
  // leaving the page ends the upload in hand
  useEffect(() => () => abort.current?.abort(), []);

  const change = (fn: (l: Entry[]) => Entry[]) => {
    all.current = fn(all.current);
    setList(all.current);
  };
  const patch = (uid: number, v: Partial<Entry>) => change((l) => l.map((e) => (e.uid === uid ? { ...e, ...v } : e)));

  function add(files: FileList | File[] | null) {
    // chapters picked together go up in the order of their names («2» before «10»)
    const picked = [...(files ?? [])].sort((a, b) => a.name.localeCompare(b.name, "en", { numeric: true }));
    if (!picked.length) return;
    change((l) => [
      ...l,
      ...picked.map((file): Entry => {
        const note = refusal(file, limit);
        return { uid: ++seq, file, title: titleOf(file.name), state: note ? "bad" : "wait", p: 0, note };
      }),
    ]);
    const refused = picked.filter((f) => refusal(f, limit)).length;
    setSaid(refused ? `${faNum(refused)} پرونده پذیرفته نشد.` : `${faNum(picked.length)} پرونده در صف است.`);
  }

  async function run() {
    if (busy.current) return;
    busy.current = true;
    setRunning(true);
    let made = 0;
    for (;;) {
      const next = all.current.find((e) => e.state === "wait");
      if (!next) break;
      const ctl = new AbortController();
      abort.current = ctl;
      patch(next.uid, { state: "up", p: 0, note: "" });
      const res = await sendPart(next.file, { itemId, title_fa: next.title }, (p) => patch(next.uid, { p }), ctl.signal);
      if (res.ok) {
        made += 1;
        patch(next.uid, { state: "done", p: 1 });
      } else if (res.stopped) {
        patch(next.uid, { state: "stopped", p: 0 });
        break;
      } else {
        patch(next.uid, { state: "bad", p: 0, note: res.error });
      }
    }
    abort.current = null;
    busy.current = false;
    setRunning(false);
    const bad = all.current.filter((e) => e.state === "bad").length;
    const text = `${faNum(made)} بخش افزوده شد${bad ? `؛ ${faNum(bad)} پرونده پذیرفته نشد` : ""}.`;
    setSaid(text);
    if (made) toast(text, bad ? "bad" : "ok");
  }

  const drop = (e: DragEvent) => {
    e.preventDefault();
    setOver(false);
    add(e.dataTransfer.files);
  };
  const waiting = list.filter((e) => e.state === "wait").length;
  const finished = list.filter((e) => e.state === "done").length;

  return (
    <div className="ad-dg-up">
      <div
        className="ad-file ad-dg-drop"
        data-empty=""
        data-over={over ? "" : undefined}
        onDragOver={(e) => {
          e.preventDefault();
          setOver(true);
        }}
        onDragLeave={() => setOver(false)}
        onDrop={drop}
      >
        <ClipIcon />
        <span>
          <button type="button" className="ad-link" onClick={() => input.current?.click()}>
            پرونده‌ها را برگزینید
          </button>{" "}
          یا همین‌جا رها کنید
          <small>
            شنیدنی: MP3، M4A، M4B، OGG · پرونده: PDF، EPUB · هر پرونده تا {sizeFa(limit)} · چند پرونده با هم، به ترتیب نامشان، چند بخش می‌شوند.
          </small>
        </span>
        <input
          ref={input}
          type="file"
          className="sr"
          tabIndex={-1}
          multiple
          accept={ACCEPT}
          aria-label="برگزیدن پرونده‌های بخش‌ها"
          onChange={(e) => {
            add(e.target.files);
            e.target.value = "";
          }}
        />
      </div>

      {list.length ? (
        <ul className="ad-dg-queue">
          {list.map((e, i) => {
            const kind = partKindOf(e.file.name);
            return (
              <li key={e.uid} data-state={e.state}>
                <div className="ad-dg-q-main">
                  {e.state === "wait" || e.state === "stopped" ? (
                    <input className="ad-input" value={e.title} maxLength={200} disabled={e.state !== "wait" && e.state !== "stopped"} onChange={(ev) => patch(e.uid, { title: ev.target.value })} aria-label={`عنوان بخش ${faNum(i + 1)}`} placeholder="عنوان بخش" />
                  ) : (
                    <b>{e.title || titleOf(e.file.name)}</b>
                  )}
                  <small>
                    <span className="ad-file-name">{e.file.name}</span>
                    <span>{sizeFa(e.file.size)}</span>
                    {kind ? <span>{PART_MARK[kind]}</span> : null}
                  </small>
                </div>
                <div className="ad-dg-q-state">
                  {e.state === "up" ? (
                    <>
                      <span className="ad-num">{e.p >= 1 ? "در حال ثبت…" : percent(e.p)}</span>
                      <button type="button" className="ad-btn ad-btn-quiet ad-btn-small" onClick={() => abort.current?.abort()}>
                        توقف
                      </button>
                    </>
                  ) : e.state === "done" ? (
                    <span className="ad-dg-ok">افزوده شد</span>
                  ) : (
                    <>
                      {e.state === "wait" ? <span className="ad-muted">در صف</span> : e.state === "stopped" ? <span className="ad-muted">متوقف شد</span> : null}
                      {(e.state === "stopped" || (e.state === "bad" && !refusal(e.file, limit))) && !running ? (
                        <button type="button" className="ad-btn ad-btn-quiet ad-btn-small" onClick={() => patch(e.uid, { state: "wait", note: "" })}>
                          دوباره
                        </button>
                      ) : null}
                      <button type="button" className="ad-btn ad-btn-quiet ad-btn-small" onClick={() => change((l) => l.filter((x) => x.uid !== e.uid))} aria-label={`برداشتن ${e.file.name} از صف`}>
                        برداشتن
                      </button>
                    </>
                  )}
                </div>
                {e.state === "up" ? <Bar p={e.p} label={`بارگذاری ${e.file.name}`} /> : null}
                {e.note ? (
                  <p className="ad-bad" role="alert">
                    {e.note}
                  </p>
                ) : null}
              </li>
            );
          })}
        </ul>
      ) : null}

      {list.length ? (
        <div className="ad-dg-foot">
          <button type="button" className="ad-btn" disabled={running || !waiting} aria-busy={running || undefined} onClick={run}>
            {running ? "در حال بارگذاری…" : waiting ? `بارگذاری ${faNum(waiting)} پرونده` : "بارگذاری"}
          </button>
          {finished && !running ? (
            <button type="button" className="ad-btn ad-btn-quiet" onClick={() => change((l) => l.filter((e) => e.state !== "done"))}>
              پاک‌کردن انجام‌شده‌ها
            </button>
          ) : null}
        </div>
      ) : null}
      <p className="sr" role="status">
        {said}
      </p>
    </div>
  );
}

/**
 * «جایگزینی پرونده» on a part that exists: the new file takes the place of the old one (or of a direct link);
 * the part keeps its title, its place and its «نمونه».
 */
export function ReplaceFile({ itemId, partId, kind, limit, label = "جایگزینی پرونده" }: { itemId: string; partId: string; kind: "audio" | "file"; limit: number; label?: string }) {
  const [p, setP] = useState<number | null>(null);
  const [bad, setBad] = useState("");
  const abort = useRef<AbortController | null>(null);
  const input = useRef<HTMLInputElement>(null);
  useUnsaved(p !== null);
  useEffect(() => () => abort.current?.abort(), []);

  async function send(file: File | undefined) {
    if (!file) return;
    const no = refusal(file, limit, kind);
    setBad(no);
    if (no) return;
    const ctl = new AbortController();
    abort.current = ctl;
    setP(0);
    const res = await sendPart(file, { itemId, partId }, setP, ctl.signal);
    abort.current = null;
    setP(null);
    if (res.ok) toast(res.message ?? "پرونده جایگزین شد.");
    else if (!res.stopped) setBad(res.error);
  }

  return (
    <span className="ad-dg-replace">
      {p === null ? (
        <button type="button" className="ad-btn ad-btn-line ad-btn-small" onClick={() => input.current?.click()}>
          {label}
        </button>
      ) : (
        <>
          <span className="ad-num">{p >= 1 ? "در حال ثبت…" : percent(p)}</span>
          <button type="button" className="ad-btn ad-btn-quiet ad-btn-small" onClick={() => abort.current?.abort()}>
            توقف
          </button>
          <Bar p={p} label="بارگذاری پروندۀ جایگزین" />
        </>
      )}
      <input
        ref={input}
        type="file"
        className="sr"
        tabIndex={-1}
        accept={PART_ACCEPT[kind]}
        aria-label={label}
        onChange={(e) => {
          void send(e.target.files?.[0]);
          e.target.value = "";
        }}
      />
      {bad ? (
        <span className="ad-bad" role="alert">
          {bad}
        </span>
      ) : null}
    </span>
  );
}
