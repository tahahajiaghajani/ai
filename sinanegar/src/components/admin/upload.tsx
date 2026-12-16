"use client";

import { useEffect, useId, useRef, useState, type CSSProperties, type DragEvent } from "react";
import { faNum } from "@/lib/i18n";
import type { FileRef, Pic } from "@/lib/types";
import { ClipIcon, PlusIcon } from "@/components/admin/ui";
import type { UploadAnswer } from "@/components/admin/types";

/**
 * Pictures and files of the panel. A picture never leaves the browser as it was chosen: it is decoded here,
 * drawn at the widths the site serves, encoded as WebP (JPEG where the browser cannot), given a tiny blurred
 * preview, and only then posted to /api/admin/upload — so a twelve-megabyte photograph from a phone costs the
 * site two small files. Three fields:
 *
 *   <ImageInput name="cover" label="تصویر اصلی" initial={pic} />            one picture
 *   <ImagesInput name="gallery" label="تصویرهای بیشتر" initial={pics} />    several, in an order the manager arranges
 *   <FileInput name="file" label="پرونده" initial={fileRef} />              a PDF, EPUB, MP3 or ZIP (4 MB at most)
 *
 * Each keeps the id(s) in hidden input(s) called `name`, so it works inside any <form>; `onChange` reports the
 * value and `onBusy` tells while an upload is on its way (a form should not be sent then).
 */

// in step with lib/media.ts (server-only): UPLOAD_WIDTHS, MAX_IMAGE_BYTES, MAX_FILE_BYTES and the BLUR pattern
const WIDTHS = [640, 1280];
const MAX_IMAGE_BYTES = 900_000;
const MAX_FILE_BYTES = 4_000_000;
const MAX_BLUR_CHARS = 1200;
const QUALITIES = [0.82, 0.72, 0.6, 0.46];
const FILE_ACCEPT = ".pdf,.epub,.mp3,.zip";

const NOT_IMAGE = "این پرونده تصویر نیست یا مرورگر نمی‌تواند آن را بخواند.";
const OFFLINE = "فرستادن انجام نشد. اتصال اینترنت را بررسی کنید و دوباره بیازمایید.";

// ───────── in the browser: decode, draw, encode ─────────

type Source = { image: CanvasImageSource; w: number; h: number; close: () => void };

async function decode(file: File): Promise<Source> {
  if (typeof createImageBitmap === "function") {
    try {
      // `from-image` turns a phone's photograph the way its EXIF says
      const bmp = await createImageBitmap(file, { imageOrientation: "from-image" });
      return { image: bmp, w: bmp.width, h: bmp.height, close: () => bmp.close() };
    } catch {}
  }
  const url = URL.createObjectURL(file);
  try {
    const img = new Image();
    img.src = url;
    await img.decode();
    if (!img.naturalWidth || !img.naturalHeight) throw new Error("empty");
    return { image: img, w: img.naturalWidth, h: img.naturalHeight, close: () => URL.revokeObjectURL(url) };
  } catch {
    URL.revokeObjectURL(url);
    throw new Error(NOT_IMAGE);
  }
}

function canvasOf(image: CanvasImageSource, w: number, h: number, flat: boolean): HTMLCanvasElement {
  const c = document.createElement("canvas");
  c.width = Math.max(1, Math.round(w));
  c.height = Math.max(1, Math.round(h));
  const ctx = c.getContext("2d");
  if (!ctx) throw new Error(NOT_IMAGE);
  if (flat) {
    // JPEG has no transparency: lay the picture on white paper instead of black
    ctx.fillStyle = "#ffffff";
    ctx.fillRect(0, 0, c.width, c.height);
  }
  ctx.imageSmoothingEnabled = true;
  ctx.imageSmoothingQuality = "high";
  ctx.drawImage(image, 0, 0, c.width, c.height);
  return c;
}

const blobOf = (c: HTMLCanvasElement, type: string, quality: number) => new Promise<Blob | null>((done) => c.toBlob(done, type, quality));

type Prepared = { w: number; h: number; blur: string; variants: { width: number; blob: Blob }[] };

/** the widths to store: 640 and 1280, never larger than the picture itself (a narrow original keeps its own width) */
export function widthsFor(w: number): number[] {
  const large = Math.min(w, WIDTHS[WIDTHS.length - 1]);
  return [...WIDTHS.filter((x) => x < large), large];
}

async function prepare(file: File): Promise<Prepared> {
  const src = await decode(file);
  try {
    const widths = widthsFor(src.w);
    const large = widths[widths.length - 1];
    // a very large photograph is halved step by step first: one big jump down looks jagged
    let image: CanvasImageSource = src.image;
    let w = src.w;
    let h = src.h;
    while (w / 2 >= large) {
      image = canvasOf(image, w / 2, h / 2, false);
      w /= 2;
      h /= 2;
    }
    const ratio = src.h / src.w;
    let type = "image/webp";
    const variants: Prepared["variants"] = [];
    for (const width of widths) {
      let c = canvasOf(image, width, width * ratio, type === "image/jpeg");
      let blob: Blob | null = null;
      for (const q of QUALITIES) {
        blob = await blobOf(c, type, q);
        // a browser that cannot write WebP answers with a PNG: fall back to JPEG for every width
        if (blob && blob.type !== type && type === "image/webp") {
          type = "image/jpeg";
          c = canvasOf(image, width, width * ratio, true);
          blob = await blobOf(c, type, q);
        }
        if (blob && blob.type === type && blob.size <= MAX_IMAGE_BYTES) break;
        blob = null;
      }
      if (!blob) throw new Error("این تصویر را نمی‌توان به اندازۀ مناسب سایت درآورد. تصویر دیگری برگزینید.");
      variants.push({ width, blob });
    }
    // the placeholder a page shows while the picture loads: sixteen pixels wide, as a short data URL
    const tiny = canvasOf(image, 16, Math.max(1, Math.min(48, 16 * ratio)), true);
    let blur = "";
    for (const q of [0.5, 0.25]) {
      const url = tiny.toDataURL(type, q);
      if (url.startsWith(`data:${type};base64,`) && url.length - `data:${type};base64,`.length <= MAX_BLUR_CHARS) {
        blur = url;
        break;
      }
    }
    return { w: large, h: Math.max(1, Math.round(large * ratio)), blur, variants };
  } finally {
    src.close();
  }
}

/** multipart POST with progress (fetch cannot tell how much has gone) */
function post(form: FormData, onProgress: (part: number) => void): Promise<UploadAnswer> {
  return new Promise((done) => {
    const x = new XMLHttpRequest();
    x.open("POST", "/api/admin/upload");
    x.responseType = "json";
    x.upload.onprogress = (e) => e.lengthComputable && onProgress(e.loaded / e.total);
    x.onload = () => {
      const res = x.response as UploadAnswer | null;
      if (res && typeof res === "object" && "ok" in res) done(res);
      else done({ ok: false, error: x.status === 413 ? "حجم پرونده از اندازۀ پذیرفتنی بیشتر است." : OFFLINE });
    };
    x.onerror = x.onabort = x.ontimeout = () => done({ ok: false, error: OFFLINE });
    x.send(form);
  });
}

type Sent<T> = { ok: true; value: T } | { ok: false; error: string };

/** One picture, from the file the manager chose to a stored Pic. `onProgress` gets 0…1 (the first tenth is the drawing). */
export async function uploadImage(file: File, onProgress: (part: number) => void = () => {}): Promise<Sent<Pic>> {
  let p: Prepared;
  try {
    p = await prepare(file);
  } catch (e) {
    return { ok: false, error: e instanceof Error && e.message ? e.message : NOT_IMAGE };
  }
  onProgress(0.1);
  const form = new FormData();
  form.set("kind", "image");
  form.set("name", file.name.slice(0, 120));
  form.set("w", String(p.w));
  form.set("h", String(p.h));
  form.set("blur", p.blur);
  for (const v of p.variants) form.append("v", v.blob, String(v.width));
  const res = await post(form, (part) => onProgress(0.1 + part * 0.9));
  if (!res.ok) return res;
  return res.pic ? { ok: true, value: { ...res.pic, id: res.id } } : { ok: false, error: OFFLINE };
}

export async function uploadFile(file: File, onProgress: (part: number) => void = () => {}): Promise<Sent<FileRef>> {
  if (file.size > MAX_FILE_BYTES) return { ok: false, error: "حجم پرونده از ۴ مگابایت بیشتر است." };
  if (!file.size) return { ok: false, error: "این پرونده خالی است." };
  const form = new FormData();
  form.set("kind", "file");
  form.set("file", file, file.name);
  const res = await post(form, onProgress);
  if (!res.ok) return res;
  return res.file ? { ok: true, value: res.file } : { ok: false, error: OFFLINE };
}

// ───────── the fields ─────────

type Tile = { key: string; pic?: Pic; preview?: string; part?: number; error?: string };

let tileSeq = 0;
const newKey = () => `u${++tileSeq}`;
const isPicture = (f: File) => f.type.startsWith("image/") || /\.(jpe?g|png|webp|avif|gif|bmp|heic|heif)$/i.test(f.name);
const dropped = (e: DragEvent) => (e.dataTransfer.types.includes("Files") ? Array.from(e.dataTransfer.files) : null);

const Arrow = ({ back = false }: { back?: boolean }) => (
  <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
    <path d={back ? "M5 12h14M13 6l6 6-6 6" : "M19 12H5M11 6l-6 6 6 6"} />
  </svg>
);
const Cross = () => (
  <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" aria-hidden="true">
    <path d="M6 6l12 12M18 6 6 18" />
  </svg>
);

/** the picture of one tile: the stored one, or the chosen file while it travels, under its progress or its error */
function TilePic({ tile, alt, n }: { tile: Tile; alt: string; n?: number }) {
  // a file the browser cannot draw (or one that was refused) shows its message on plain paper, not a broken picture
  const [broken, setBroken] = useState(false);
  const src = tile.error || broken ? undefined : (tile.pic?.src ?? tile.preview);
  return (
    <span className="ad-up-pic" style={tile.pic?.blur ? { backgroundImage: `url(${tile.pic.blur})`, backgroundSize: "cover" } : undefined}>
      {src ? <img src={src} alt={alt} draggable={false} onError={() => setBroken(true)} /> : null}
      {n ? <span className="ad-up-n">{faNum(n)}</span> : null}
      {tile.error ? (
        <span className="ad-up-wait" role="alert">
          {tile.error}
        </span>
      ) : tile.pic ? null : (
        <span className="ad-up-wait" style={{ "--p": tile.part ?? 0 } as CSSProperties}>
          {(tile.part ?? 0) < 0.1 ? "آماده‌سازی…" : `${faNum(Math.round((tile.part ?? 0) * 100))}٪`}
        </span>
      )}
    </span>
  );
}

/**
 * Several pictures in the order the manager gives them: add (many at once, or drop them on the tile), remove,
 * and move with the two arrows of each tile or by dragging. `max` caps the row.
 */
export function ImagesInput({ name, label, initial = [], max = 30, onChange, onBusy }: { name?: string; label: string; initial?: Pic[]; max?: number; onChange?: (pics: Pic[]) => void; onBusy?: (busy: boolean) => void }) {
  const [tiles, setTiles] = useState<Tile[]>(() => initial.map((pic) => ({ key: pic.id ?? newKey(), pic })));
  const [said, setSaid] = useState("");
  const [fault, setFault] = useState("");
  const [over, setOver] = useState<string | null>(null);
  const [drag, setDrag] = useState<string | null>(null);
  const dragging = useRef<string | null>(null);
  const input = useRef<HTMLInputElement>(null);
  const row = useRef<HTMLUListElement>(null);
  // a tile moved or removed with the keyboard takes its buttons along: the focus is put back where the hand is
  const refocus = useRef<{ key: string; dir: "prev" | "next" } | "add" | null>(null);
  const hooks = useRef({ onChange, onBusy });
  hooks.current = { onChange, onBusy };
  const single = max === 1;

  const stored = tiles.filter((t) => t.pic).map((t) => t.pic!.id).join(",");
  const busy = tiles.some((t) => !t.pic && !t.error);
  const told = useRef(stored);
  // the form above hears of a change after it has happened here (never during this component's own render)
  useEffect(() => {
    if (told.current === stored) return;
    told.current = stored;
    hooks.current.onChange?.(tiles.filter((t) => t.pic).map((t) => t.pic!));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [stored]);
  useEffect(() => hooks.current.onBusy?.(busy), [busy]);
  // the chosen files are shown from memory while they travel: give the memory back afterwards
  const previews = useRef(new Set<string>());
  useEffect(() => () => previews.current.forEach((u) => URL.revokeObjectURL(u)), []);
  useEffect(() => {
    const want = refocus.current;
    refocus.current = null;
    const root = row.current;
    if (!want || !root) return;
    if (want === "add") return (root.querySelector<HTMLElement>(".ad-up-add") ?? root.querySelector<HTMLElement>(".ad-up-tools button:last-child"))?.focus();
    const tile = root.querySelector(`[data-key="${want.key}"]`);
    (tile?.querySelector<HTMLElement>(`button[data-move="${want.dir}"]:not(:disabled)`) ?? tile?.querySelector<HTMLElement>("button[data-move]:not(:disabled)"))?.focus();
  });

  const patch = (key: string, next: Partial<Tile>) => setTiles((list) => list.map((t) => (t.key === key ? { ...t, ...next } : t)));

  async function add(offered: File[]) {
    const files = offered.filter(isPicture);
    const room = single ? 1 : max - tiles.filter((t) => !t.error).length;
    const chosen = files.slice(0, Math.max(0, room));
    // what is left out is said, never dropped in silence
    setFault(files.length < offered.length ? NOT_IMAGE : files.length <= chosen.length ? "" : single ? "این‌جا تنها یک تصویر جا می‌گیرد؛ نخستین تصویر گذاشته شد." : `بیش از ${faNum(max)} تصویر پذیرفته نیست؛ بقیه کنار گذاشته شد.`);
    if (!chosen.length) return;
    const fresh = chosen.map((file) => {
      const preview = URL.createObjectURL(file);
      previews.current.add(preview);
      return { file, tile: { key: newKey(), preview, part: 0 } as Tile };
    });
    // one picture: the new one takes the place of the old — which comes back if the new one is refused
    const before = tiles.filter((t) => t.pic);
    setTiles((list) => (single ? fresh.map((f) => f.tile) : [...list.filter((t) => !t.error), ...fresh.map((f) => f.tile)]));
    // one after the other: a phone decodes large photographs badly in parallel
    for (const { file, tile } of fresh) {
      const res = await uploadImage(file, (part) => patch(tile.key, { part }));
      if (res.ok) patch(tile.key, { pic: res.value, part: 1 });
      else if (single) {
        setTiles(before);
        setFault(res.error);
      } else patch(tile.key, { error: res.error });
      setSaid(res.ok ? "تصویر افزوده شد." : res.error);
    }
  }

  const remove = (key: string) => {
    refocus.current = "add";
    setTiles((all) => all.filter((t) => t.key !== key));
    setSaid("تصویر برداشته شد.");
  };
  const move = (key: string, to: number, dir?: "prev" | "next") => {
    if (to < 0 || to >= tiles.length) return;
    if (dir) refocus.current = { key, dir };
    setTiles((all) => {
      const from = all.findIndex((t) => t.key === key);
      if (from < 0 || to >= all.length || from === to) return all;
      const next = [...all];
      next.splice(to, 0, next.splice(from, 1)[0]);
      return next;
    });
    setSaid(`تصویر به جای ${faNum(to + 1)} رفت.`);
  };

  const full = !single && tiles.filter((t) => !t.error).length >= max;
  // a refused file is not one of the pictures: the number on a tile is what `image:2` in a text counts
  const numbers = tiles.map((t, i) => (t.error ? 0 : tiles.slice(0, i + 1).filter((x) => !x.error).length));
  return (
    <div
      role="group"
      aria-label={label}
      onDragOver={(e) => {
        // pictures dragged in from the desk land anywhere on the field (a tile being moved is not a file)
        if (dragging.current || !dropped(e)) return;
        e.preventDefault();
        setOver("+");
      }}
      onDragLeave={() => setOver((k) => (k === "+" ? null : k))}
      onDrop={(e) => {
        const files = dragging.current ? null : dropped(e);
        if (!files) return;
        e.preventDefault();
        setOver(null);
        void add(files);
      }}
    >
      <ul ref={row} className="ad-ups">
        {tiles.map((t, i) => (
          <li
            key={t.key}
            className="ad-up"
            data-key={t.key}
            data-bad={t.error ? "" : undefined}
            data-over={over === t.key ? "" : undefined}
            data-drag={drag === t.key ? "" : undefined}
            draggable={!single && !!t.pic}
            onDragStart={(e) => {
              dragging.current = t.key;
              e.dataTransfer.effectAllowed = "move";
              e.dataTransfer.setData("text/plain", t.key);
              // after the browser has taken its picture of the tile, the tile itself fades
              requestAnimationFrame(() => setDrag(dragging.current));
            }}
            onDragEnd={() => {
              dragging.current = null;
              setDrag(null);
              setOver(null);
            }}
            onDragOver={(e) => {
              if (!dragging.current || dragging.current === t.key) return;
              e.preventDefault();
              setOver(t.key);
            }}
            onDragLeave={() => setOver((k) => (k === t.key ? null : k))}
            onDrop={(e) => {
              if (!dragging.current) return;
              e.preventDefault();
              move(dragging.current, i);
              dragging.current = null;
              setDrag(null);
              setOver(null);
            }}
          >
            <TilePic tile={t} alt={single ? label : `${label}، ${faNum(numbers[i])}`} n={single ? undefined : numbers[i]} />
            {t.pic && name ? <input type="hidden" name={name} value={t.pic.id ?? ""} /> : null}
            <div className="ad-up-tools">
              {single ? (
                <button type="button" className="ad-btn ad-btn-quiet ad-btn-small" style={{ inlineSize: "auto" }} onClick={() => input.current?.click()}>
                  جایگزینی
                </button>
              ) : t.error ? null : (
                <>
                  <button type="button" data-move="prev" aria-label={`بردن تصویر ${faNum(numbers[i])} به پیش`} title="به پیش" disabled={i === 0} onClick={() => move(t.key, i - 1, "prev")}>
                    <Arrow back />
                  </button>
                  <button type="button" data-move="next" aria-label={`بردن تصویر ${faNum(numbers[i])} به پس`} title="به پس" disabled={i === tiles.length - 1} onClick={() => move(t.key, i + 1, "next")}>
                    <Arrow />
                  </button>
                </>
              )}
              <button type="button" aria-label={t.error ? "برداشتن این پیام" : single ? "برداشتن تصویر" : `برداشتن تصویر ${faNum(numbers[i])}`} title="برداشتن" onClick={() => remove(t.key)}>
                <Cross />
              </button>
            </div>
          </li>
        ))}
        {full || (single && tiles.length) ? null : (
          <li>
            <button type="button" className="ad-up-add" data-over={over === "+" ? "" : undefined} onClick={() => input.current?.click()}>
              <PlusIcon />
              <span>{single ? "برگزیدن تصویر" : "افزودن تصویر"}</span>
            </button>
          </li>
        )}
      </ul>
      <input
        ref={input}
        type="file"
        accept="image/*"
        multiple={!single}
        hidden
        aria-label={label}
        onChange={(e) => {
          const files = Array.from(e.target.files ?? []);
          e.target.value = "";
          void add(files);
        }}
      />
      {fault ? (
        <span className="ad-bad" role="alert">
          {fault}
        </span>
      ) : null}
      <span className="sr" role="status" aria-live="polite">
        {said}
      </span>
    </div>
  );
}

/** One picture (a cover): choose, replace, remove. */
export function ImageInput({ name, label, initial = null, onChange, onBusy }: { name?: string; label: string; initial?: Pic | null; onChange?: (pic: Pic | null) => void; onBusy?: (busy: boolean) => void }) {
  return <ImagesInput name={name} label={label} initial={initial ? [initial] : []} max={1} onChange={onChange ? (pics) => onChange(pics[0] ?? null) : undefined} onBusy={onBusy} />;
}

const sizeOf = (bytes: number) => (bytes >= 1_000_000 ? `${faNum((bytes / 1_000_000).toFixed(1))} مگابایت` : `${faNum(Math.max(1, Math.round(bytes / 1000)))} کیلوبایت`);

/** One public file that visitors may download (a PDF of an article, say). `accept` narrows the picker. */
export function FileInput({ name, label, initial = null, accept = FILE_ACCEPT, onChange, onBusy }: { name?: string; label: string; initial?: FileRef | null; accept?: string; onChange?: (file: FileRef | null) => void; onBusy?: (busy: boolean) => void }) {
  const [file, setFile] = useState<FileRef | null>(initial);
  const [part, setPart] = useState<number | null>(null);
  const [error, setError] = useState("");
  const [over, setOver] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  const pick = useRef<HTMLButtonElement>(null);
  const id = useId();

  async function send(f: File | undefined) {
    if (!f || part !== null) return;
    setError("");
    setPart(0);
    onBusy?.(true);
    const res = await uploadFile(f, setPart);
    setPart(null);
    onBusy?.(false);
    if (!res.ok) return setError(res.error);
    setFile(res.value);
    onChange?.(res.value);
  }

  return (
    <div role="group" aria-label={label}>
      <div
        className="ad-file"
        data-empty={file ? undefined : ""}
        data-over={over ? "" : undefined}
        onDragOver={(e) => {
          if (!dropped(e)) return;
          e.preventDefault();
          setOver(true);
        }}
        onDragLeave={() => setOver(false)}
        onDrop={(e) => {
          const files = dropped(e);
          if (!files) return;
          e.preventDefault();
          setOver(false);
          void send(files[0]);
        }}
      >
        <ClipIcon />
        {file ? (
          <>
            <a href={file.url} target="_blank" rel="noopener" className="ad-file-name ad-link">
              {file.name}
            </a>
            <small>{sizeOf(file.size)}</small>
          </>
        ) : (
          <span className="ad-muted">{part === null ? "پرونده‌ای گذاشته نشده است." : "در حال فرستادن…"}</span>
        )}
        <span className="ad-actions">
          <button ref={pick} type="button" className="ad-btn ad-btn-line ad-btn-small" disabled={part !== null} aria-describedby={error ? `${id}-e` : undefined} onClick={() => input.current?.click()}>
            {file ? "جایگزینی" : "برگزیدن پرونده"}
          </button>
          {file ? (
            <button
              type="button"
              className="ad-btn ad-btn-quiet ad-btn-small"
              disabled={part !== null}
              onClick={() => {
                setFile(null);
                onChange?.(null);
                pick.current?.focus();
              }}
            >
              برداشتن
            </button>
          ) : null}
        </span>
        {part === null ? null : <span className="ad-file-bar" role="progressbar" aria-label="فرستادن پرونده" aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(part * 100)} style={{ "--p": part } as CSSProperties} />}
      </div>
      {name ? <input type="hidden" name={name} value={file?.id ?? ""} /> : null}
      <input
        ref={input}
        type="file"
        accept={accept}
        hidden
        aria-label={label}
        onChange={(e) => {
          const f = e.target.files?.[0];
          e.target.value = "";
          void send(f);
        }}
      />
      {error ? (
        <span id={`${id}-e`} className="ad-bad" role="alert">
          {error}
        </span>
      ) : null}
    </div>
  );
}
