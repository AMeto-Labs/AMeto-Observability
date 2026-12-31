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
  '#FB923C', '#BABC88', '#22D3EE', '#62BC4F',
  '#A2A788', '#4ADE80', '#FACC15', '#FF7F7D',
] as const;

/** Neutral fallback for an empty/unknown service. */
const NO_SERVICE = 'var(--txt-muted)';

/** FNV-ish rolling hash → palette index. Cheap and stable. */
function fromPalette(name: string | null | undefined, palette: readonly string[]): string {
  if (!name) return NO_SERVICE;
  let h = 0;
  for (let i = 0; i < name.length; i++) h = (h * 31 + name.charCodeAt(i)) >>> 0;
  return palette[h % palette.length];
}

export function serviceColor(name: string | null | undefined): string {
  return fromPalette(name, SERVICE_PALETTE);
}

// Stats and Traces share these colours for bars, legends and service markers.
// Keep amber and coral for warnings and errors.
const CHART_PALETTE = [
  '#70C5BC', '#91B9DC', '#BDCDA2', '#69AEC1',
  '#CAD3DC', '#83D9BB', '#96A9BC', '#A6DDE4',
  '#80B69C', '#B0C8E5', '#92B3AC', '#58CDBB',
] as const;

export function chartServiceColor(name: string | null | undefined): string {
  return fromPalette(name, CHART_PALETTE);
}

export function chartSeriesColor(index: number): string {
  return CHART_PALETTE[index % CHART_PALETTE.length];
}
