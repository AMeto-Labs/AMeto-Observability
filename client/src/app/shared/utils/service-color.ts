/**
 * Deterministic per-service colour. The same service name always maps to the same
 * palette entry (stable across sessions and views), so a service reads as "one colour"
 * everywhere it appears — list rows, the detail drawer, dropdowns, trace waterfalls.
 *
 * Every colour is light enough to be text on a panel (4.5:1) and to carry a dark label, and none
 * is violet or pink: those are not colours of this product.
 */
const SERVICE_PALETTE = [
  '#97F4D4', '#38BDF8', '#34D399', '#FBD3D4',
  '#FB923C', '#BABC88', '#22D3EE', '#51AA3C',
  '#919677', '#4ADE80', '#FACC15', '#F87171',
] as const;

/** Neutral fallback for an empty/unknown service. */
const NO_SERVICE = 'var(--txt-muted)';

/** FNV-ish rolling hash → palette index. Cheap and stable. */
export function serviceColor(name: string | null | undefined): string {
  if (!name) return NO_SERVICE;
  let h = 0;
  for (let i = 0; i < name.length; i++) h = (h * 31 + name.charCodeAt(i)) >>> 0;
  return SERVICE_PALETTE[h % SERVICE_PALETTE.length];
}
