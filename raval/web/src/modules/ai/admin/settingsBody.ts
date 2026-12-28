import type { AiSettings } from "../types";

/**
 * The "ai" settings section to save: the form's whole store over the saved section. The store holds every field set
 * from the saved values, also those of panels never opened (validateFields only returns mounted fields); an empty
 * value never replaces a saved one (the server cannot read null as a number), and extraArgs is typed as one line.
 */
export function settingsBody(saved: AiSettings, values: Record<string, unknown>): AiSettings {
  const body: Record<string, unknown> = { ...saved };
  for (const [key, value] of Object.entries(values)) if (value !== null && value !== undefined) body[key] = value;
  const extra = values.extraArgs;
  body.extraArgs =
    extra === null || extra === undefined ? saved.extraArgs : Array.isArray(extra) ? extra.map(String) : String(extra).split(/\s+/).filter(Boolean);
  body.features = { ...saved.features, ...((values.features as Record<string, boolean> | undefined) ?? {}) };
  return body as unknown as AiSettings;
}
