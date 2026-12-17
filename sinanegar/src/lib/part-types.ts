import type { PartKind } from "@/lib/types";

/**
 * What a part of a digital work may be made of. Shared by the panel's upload form (browser), the server that
 * checks an upload again, and the tests — no server-only import here.
 */
export const AUDIO_EXT = ["mp3", "m4a", "m4b", "ogg"] as const;
export const FILE_EXT = ["pdf", "epub"] as const;

export const PART_ACCEPT: Record<Exclude<PartKind, "text">, string> = {
  audio: ".mp3,.m4a,.m4b,.ogg,audio/mpeg,audio/mp4,audio/ogg",
  file: ".pdf,.epub,application/pdf,application/epub+zip",
};

export const PART_KIND_LABELS: Record<PartKind, string> = { audio: "شنیدنی", file: "پرونده (PDF یا EPUB)", text: "خواندنی روی سایت" };

export function extOfName(name: string): string {
  const m = /\.([A-Za-z0-9]{1,5})(?:[?#].*)?$/.exec(name);
  return m ? m[1].toLowerCase() : "";
}

/** audio → «audio», a document → «file», anything else → null (not accepted) */
export function partKindOf(name: string): Exclude<PartKind, "text"> | null {
  const ext = extOfName(name);
  if ((AUDIO_EXT as readonly string[]).includes(ext)) return "audio";
  if ((FILE_EXT as readonly string[]).includes(ext)) return "file";
  return null;
}

/** do these first bytes belong to a file of this extension? (never trust the name the browser sent) */
export function sniffPart(ext: string, b: Uint8Array): boolean {
  const ascii = (from: number, to: number) => String.fromCharCode(...b.subarray(from, to));
  switch (ext) {
    case "mp3":
      return b.length > 3 && (ascii(0, 3) === "ID3" || (b[0] === 0xff && (b[1] & 0xe0) === 0xe0));
    case "m4a":
    case "m4b":
      return b.length > 11 && ascii(4, 8) === "ftyp";
    case "ogg":
      return b.length > 3 && ascii(0, 4) === "OggS";
    case "pdf":
      return b.length > 4 && ascii(0, 5) === "%PDF-";
    case "epub":
      return b.length > 3 && b[0] === 0x50 && b[1] === 0x4b && b[2] === 0x03 && b[3] === 0x04;
    default:
      return false;
  }
}

/** 3725 → «1:02:05», 185 → «3:05» (digits are localised by the caller) */
export function clock(seconds: number): string {
  const s = Math.max(0, Math.round(seconds));
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const p = (n: number) => String(n).padStart(2, "0");
  return h ? `${h}:${p(m)}:${p(s % 60)}` : `${m}:${p(s % 60)}`;
}

/** 5_400_000 → «5.1 MB» */
export function megabytes(bytes: number): string {
  if (!(bytes > 0)) return "";
  const mb = bytes / (1024 * 1024);
  return mb >= 10 ? `${Math.round(mb)} MB` : mb >= 0.1 ? `${mb.toFixed(1)} MB` : `${Math.max(1, Math.round(bytes / 1024))} KB`;
}
