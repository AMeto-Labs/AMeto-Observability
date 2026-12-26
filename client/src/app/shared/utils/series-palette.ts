/**
 * The colours of a chart's series, in the order the series are listed: metrics, a rule's preview,
 * the statistics. One list for all of them, so the third line of one chart is the third of another.
 *
 * Chosen by measurement on a card's ground (#192427), not by eye: one band of lightness, 3.9:1 or
 * more against the ground, because a series is a thin line, and neighbours in the list apart for a
 * colour-blind reader as well. No violet and no pink — those are not colours of this product.
 * A service is not a series: its colour goes with its name ({@link serviceColor}).
 */
const SERIES_PALETTE = [
  '#00A7FA', '#2DB782', '#C26E12', '#11916F', '#6BB400',
  '#E54056', '#0095B7', '#00970F', '#DB7F7A', '#868F00',
] as const;

/** The colour of the series at an index; past the tenth the list begins again. */
export function seriesColor(index: number): string {
  return SERIES_PALETTE[index % SERIES_PALETTE.length];
}
