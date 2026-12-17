import { faNum, money } from "@/lib/i18n";
import type { OrderLine } from "@/lib/types";

/** the sum of an order as a list shows it: the priced lines, and how many lines are quoted later */
export function Total({ o }: { o: { total: number; quoted: number } }) {
  if (!o.total && o.quoted) return <span className="ad-muted">پس از بررسی</span>;
  return (
    <>
      <span className="ad-num">{money("fa", o.total)}</span>
      {o.quoted ? <small className="ad-muted"> + {faNum(o.quoted)} قلم</small> : null}
    </>
  );
}

/** the price of one line: quoted later, free, or an amount */
export function LinePrice({ line, sum = false }: { line: OrderLine; sum?: boolean }) {
  if (line.price == null) return <span className="ad-muted">پس از بررسی</span>;
  if (line.price === 0) return <>رایگان</>;
  return <span className="ad-num">{money("fa", sum ? line.price * line.qty : line.price)}</span>;
}
