import { previewVerdict } from './rule-draft';

/**
 * A PREVIEW WITH NO VALUE CLAIMS NO VERDICT (#92).
 *
 * <p>POST /api/alerts/preview answers `value: null, wouldFire: false` for a window whose every point
 * is NaN or infinite — the evaluator leaves such a rule's state alone. The editor printed "→ ok" for
 * it, which reads as "this rule would resolve".</p>
 */
describe('alert preview verdict', () => {
  it('is "no data" when the preview has no value', () => {
    expect(previewVerdict({ value: null, threshold: 5, wouldFire: false })).toBe('no data');
  });

  it('is "no verdict" when a read that stopped short of the window cannot decide', () => {
    // A p95 of the newest spans, a count's floor that proves nothing: the window was not empty.
    expect(previewVerdict({ value: null, threshold: 5, wouldFire: false, partial: true })).toBe('no verdict');
    // A floor that decides is a value, as any other.
    expect(previewVerdict({ value: 9, threshold: 5, wouldFire: true, partial: true })).toBe('WOULD FIRE');
  });

  it('is the server verdict for a value, as before', () => {
    expect(previewVerdict({ value: 3, threshold: 5, wouldFire: true })).toBe('WOULD FIRE');
    expect(previewVerdict({ value: 7, threshold: 5, wouldFire: false })).toBe('ok');
    expect(previewVerdict({ value: 0, threshold: 5, wouldFire: false })).toBe('ok');   // 0 is a value
  });
});
