// Record numbers inside Persian text. To the bidi algorithm digits after Persian letters are Arabic numbers, and a
// hyphen does not join two of them, so «شماره 1405-00001» renders «00001-1405». Isolating the code keeps it whole.
import { Fragment } from "react";

/** `text` with every occurrence of `code` (a record number such as 1405-00001) isolated left-to-right. */
export function WithCode({ text, code }: { text: string; code?: string | null }) {
  if (!code || !text.includes(code)) return <>{text}</>;
  const parts = text.split(code);
  return (
    <>
      {parts.map((part, i) => (
        <Fragment key={i}>{part}{i < parts.length - 1 && <bdi dir="ltr">{code}</bdi>}</Fragment>
      ))}
    </>
  );
}

/** The same for props that take plain text only (a drawer title): Unicode isolates (LRI … PDI) around the code. */
export function isolateCode(text: string, code?: string | null): string {
  if (!code || !text.includes(code)) return text;
  return text.split(code).join("⁦" + code + "⁩");
}
