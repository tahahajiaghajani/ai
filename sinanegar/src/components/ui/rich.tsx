import { Fragment, type ReactNode } from "react";
import type { Pic } from "@/lib/types";
import { Picture } from "@/components/ui/picture";

/**
 * The small, safe markup of descriptions and «رویدادها» (never HTML): a blank line starts a paragraph,
 * `## ` / `### ` headings, `> ` a quotation, `- ` a list, **bold**, *italic*, [text](https://…) a link and
 * `![caption](image:2)` the second picture of the entry's gallery.
 */
const INLINE = /(\*\*[^*\n]+\*\*|\*[^*\n]+\*|\[[^\]\n]+\]\((?:https?:\/\/[^\s)]+|\/[^\s)]*)\))/g;

function inline(text: string, key: string): ReactNode[] {
  return text.split(INLINE).map((part, i) => {
    const k = `${key}-${i}`;
    if (part.startsWith("**") && part.endsWith("**") && part.length > 4) return <strong key={k}>{part.slice(2, -2)}</strong>;
    if (part.startsWith("*") && part.endsWith("*") && part.length > 2) return <em key={k}>{part.slice(1, -1)}</em>;
    const link = /^\[([^\]]+)\]\(([^)]+)\)$/.exec(part);
    if (link) {
      const external = /^https?:\/\//.test(link[2]);
      return (
        <a key={k} href={link[2]} {...(external ? { target: "_blank", rel: "noopener noreferrer" } : {})}>
          {link[1]}
        </a>
      );
    }
    return <Fragment key={k}>{part}</Fragment>;
  });
}

function lines(text: string, key: string): ReactNode[] {
  return text.split("\n").flatMap((line, i) => (i === 0 ? inline(line, `${key}-${i}`) : [<br key={`${key}-br${i}`} />, ...inline(line, `${key}-${i}`)]));
}

export function Rich({ text, gallery = [], className = "prose" }: { text: string; gallery?: Pic[]; className?: string }) {
  const blocks = text.replace(/\r\n/g, "\n").split(/\n{2,}/).map((b) => b.trim()).filter(Boolean);
  if (!blocks.length) return null;
  return (
    <div className={className}>
      {blocks.map((b, i) => {
        const k = `b${i}`;
        if (b.startsWith("### ")) return <h3 key={k}>{inline(b.slice(4), k)}</h3>;
        if (b.startsWith("## ")) return <h2 key={k}>{inline(b.slice(3), k)}</h2>;
        const img = /^!\[([^\]]*)\]\(image:(\d+)\)$/.exec(b);
        if (img) {
          const pic = gallery[Number(img[2]) - 1];
          if (!pic) return null;
          return (
            <figure key={k} className="figure">
              <Picture pic={pic} alt={img[1]} sizes="(min-width: 48rem) 44rem, 92vw" />
              {img[1] ? <figcaption>{img[1]}</figcaption> : null}
            </figure>
          );
        }
        const rows = b.split("\n");
        if (rows.every((r) => r.startsWith("> "))) return <blockquote key={k}>{lines(rows.map((r) => r.slice(2)).join("\n"), k)}</blockquote>;
        if (rows.every((r) => /^[-•]\s/.test(r)))
          return (
            <ul key={k}>
              {rows.map((r, j) => (
                <li key={j}>{inline(r.replace(/^[-•]\s/, ""), `${k}-${j}`)}</li>
              ))}
            </ul>
          );
        return <p key={k}>{lines(b, k)}</p>;
      })}
    </div>
  );
}
