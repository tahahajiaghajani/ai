"use client";

import { useEffect } from "react";
import { authChanged } from "@/components/site/header";

/**
 * Tells the header that the member's session may have changed. Rendered on the pages a visitor lands on after
 * signing in or out (the redirect of an action leaves nothing else to call it from).
 */
export function AuthPing() {
  useEffect(() => {
    authChanged();
  }, []);
  return null;
}
