// One choice among a few, as a row of chips that wraps (the demo's workspaces: «همه» and each workspace). It is a radio
// group — role="radiogroup" with a name, each chip role="radio" with aria-checked — with one tab stop: the chosen chip, or
// the chip the arrows reached until focus leaves the row. The arrows go from chip to chip in the order they are seen
// (under right-to-left ArrowLeft goes to the next one), ArrowDown/ArrowUp to the next and the previous, Home and End to
// the ends, and choose the chip they reach, as a radio group's arrows do; Space and Enter choose the chip that has the
// focus, as a click does. Choosing the chosen chip keeps it. The look is AntD's checkable tag (choice-chips.css), whose
// own role is a checkbox's.
import { useContext, useRef, useState, type KeyboardEvent } from "react";
import { ConfigProvider } from "antd";
import "./choice-chips.css";

export interface ChoiceChip {
  value: string;
  label: string;
}

export function ChoiceChips({ label, options, value, onChange, className }: {
  /** The group's name, for screen readers. */
  label: string;
  options: ChoiceChip[];
  value: string;
  onChange: (value: string) => void;
  className?: string;
}) {
  const { direction } = useContext(ConfigProvider.ConfigContext);
  const chips = useRef<(HTMLSpanElement | null)[]>([]);
  const [reached, setReached] = useState<number | null>(null);
  const chosen = options.findIndex((o) => o.value === value);
  const stop = reached ?? Math.max(chosen, 0);
  const go = (to: number) => {
    const i = (to + options.length) % options.length;
    setReached(i);
    chips.current[i]?.focus();
    if (i !== chosen) onChange(options[i].value);
  };
  const keyDown = (e: KeyboardEvent<HTMLSpanElement>, i: number) => {
    const next = direction === "rtl" ? "ArrowLeft" : "ArrowRight";
    const previous = direction === "rtl" ? "ArrowRight" : "ArrowLeft";
    if (e.key === next || e.key === "ArrowDown") go(i + 1);
    else if (e.key === previous || e.key === "ArrowUp") go(i - 1);
    else if (e.key === "Home") go(0);
    else if (e.key === "End") go(options.length - 1);
    else if (e.key === " " || e.key === "Enter") onChange(options[i].value);
    else return;
    e.preventDefault();
  };
  return (
    <div
      role="radiogroup"
      aria-label={label}
      className={className ? `raval-chips ${className}` : "raval-chips"}
      onBlur={(e) => {
        if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setReached(null);
      }}
    >
      {options.map((o, i) => (
        <span
          key={o.value}
          ref={(el) => {
            chips.current[i] = el;
          }}
          role="radio"
          aria-checked={i === chosen}
          tabIndex={i === stop ? 0 : -1}
          className="raval-chip"
          onClick={() => {
            setReached(i);
            onChange(o.value);
          }}
          onKeyDown={(e) => keyDown(e, i)}
        >
          {o.label}
        </span>
      ))}
    </div>
  );
}
