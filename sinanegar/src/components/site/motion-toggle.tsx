"use client";

import { setMotion, useMotion } from "@/components/fx/motion";

export function MotionToggle({ on, off }: { on: string; off: string }) {
  const motion = useMotion();
  return (
    <button type="button" className="foot-btn" onClick={() => setMotion(!motion)} aria-pressed={!motion}>
      {motion ? off : on}
    </button>
  );
}
