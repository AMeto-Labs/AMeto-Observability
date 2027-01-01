import { TestBed } from '@angular/core/testing';
import { LUCIDE_ICONS, LucideIconProvider, icons } from 'lucide-angular';
import { of } from 'rxjs';
import { vi } from 'vitest';
import {
  CUT_NOTE, FlamegraphComponent, FlamegraphNode, layoutFlamegraph, subtreeNodes,
} from './flame-graph';
import { ApiService } from '../../../core/services/api.service';

/**
 * THE FLAME GRAPH AT DEPTH (#94, from the #99 review). The server now sends a tree of any depth up
 * to 4 096 levels and marks where it stopped (`truncated`). Two things followed on this side: the
 * layout walked the tree recursively — one stack frame per level, which V8 holds and no other
 * engine was checked for — and a cut node was drawn as an ordinary leaf, so a flame graph with
 * spans missing looked complete.
 */

// ── The layout as it was: recursive. The reference the iterative one must equal to the bit. ──

function recursiveLayout(r: FlamegraphNode): FlamegraphNode[] {
  const out: FlamegraphNode[] = [];
  const walk = (n: FlamegraphNode, depth: number, x: number, w: number) => {
    n._depth = depth;
    n._x = x;
    n._w = w;
    out.push(n);
    let cx = x;
    for (const c of n.children) {
      const cw = w * (c.totalMs / n.totalMs);
      walk(c, depth + 1, cx, cw);
      cx += cw;
    }
  };
  walk(r, 0, 0, 1);
  return out;
}

function recursiveNodes(f: FlamegraphNode): Set<FlamegraphNode> {
  const nodes = new Set<FlamegraphNode>();
  const collect = (n: FlamegraphNode) => { nodes.add(n); n.children.forEach(collect); };
  collect(f);
  return nodes;
}

// ── Trees ──

let nextId = 0;
function node(totalMs: number, children: FlamegraphNode[] = [], extra: Partial<FlamegraphNode> = {}): FlamegraphNode {
  return {
    spanId: (nextId++).toString(16).padStart(16, '0'), name: 'op', service: 'svc', kind: 'Internal',
    status: 'Ok', totalMs, selfMs: 0, children, ...extra,
  };
}

/** mulberry32: a seeded generator, so a failure names the tree it failed on. */
function rng(seed: number): () => number {
  return () => {
    seed = (seed + 0x6d2b79f5) | 0;
    let t = Math.imul(seed ^ (seed >>> 15), 1 | seed);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

/** `count` nodes, each hung under a random earlier one, with uneven durations (children overlap or leave gaps, as real spans do). */
function randomTree(seed: number, count: number): FlamegraphNode {
  const r = rng(seed);
  const all = [node(1000)];
  for (let i = 1; i < count; i++) {
    const parent = all[Math.floor(r() * all.length)];
    const child = node(r() * parent.totalMs * 0.9 + 0.001);
    parent.children.push(child);
    all.push(child);
  }
  return all[0];
}

/** A spine of `levels` levels, every tenth level with a sibling, the last level cut. */
function deepTree(levels: number): FlamegraphNode {
  let bottom = node(1, [], { truncated: true });
  for (let d = levels - 2; d >= 0; d--) {
    const kids = d % 10 === 0 ? [bottom, node(0.25)] : [bottom];
    bottom = node(bottom.totalMs + (d % 10 === 0 ? 0.5 : 0.01), kids);
  }
  return bottom;
}


/** A fresh copy of the tree — iterative: `structuredClone` itself overflows on 4 096 levels here. */
function cloneTree(root: FlamegraphNode): FlamegraphNode {
  const copy = (n: FlamegraphNode): FlamegraphNode => ({ ...n, children: [] });
  const top = copy(root);
  const stack: [FlamegraphNode, FlamegraphNode][] = [[root, top]];
  while (stack.length) {
    const [from, to] = stack.pop()!;
    for (const c of from.children) {
      const cc = copy(c);
      to.children.push(cc);
      stack.push([c, cc]);
    }
  }
  return top;
}
function shape(nodes: FlamegraphNode[]): unknown[] {
  return nodes.map(n => [n.spanId, n._depth, n._x, n._w]);
}

describe('flame graph layout', () => {
  // A thousand levels: the reference takes a frame for each, and how many there are differs from one machine to another.
  it('is the recursive layout to the bit — order, depth, x and width — on a wide tree and a deep one', () => {
    for (const tree of [randomTree(7, 3_000), randomTree(8, 200), deepTree(1_000)]) {
      const expected = shape(recursiveLayout(cloneTree(tree)));
      const actual   = shape(layoutFlamegraph(cloneTree(tree)));
      expect(actual.length).toBe(expected.length);
      expect(actual).toEqual(expected);   // numbers compared with Object.is: exact
    }
  });

  it('lays out the 4 096 levels the server sends at most, each where its parent puts it', () => {
    // Down the spine first, each level at the left edge of the one above it; then the siblings, the deepest first.
    const tree = deepTree(4_096);
    const spine: unknown[] = [], siblings: unknown[] = [];
    for (let n: FlamegraphNode | undefined = tree, depth = 0, w = 1; n; n = n.children[0], depth++) {
      spine.push([n.spanId, depth, 0, w]);
      const [next, sibling] = n.children;
      if (sibling) siblings.unshift([sibling.spanId, depth + 1, w * (next.totalMs / n.totalMs), w * (sibling.totalMs / n.totalMs)]);
      if (next) w *= next.totalMs / n.totalMs;
    }
    expect(spine.length).toBe(4_096);
    expect(shape(layoutFlamegraph(tree))).toEqual([...spine, ...siblings]);
  });

  it('collects the subtree the recursive collect did — the same node objects', () => {
    const tree = randomTree(9, 2_000);
    const flat = layoutFlamegraph(tree);
    for (const f of [tree, flat[1], flat[500], flat[flat.length - 1]]) {
      const mine = subtreeNodes(f);
      const theirs = recursiveNodes(f);
      expect(mine.size).toBe(theirs.size);
      expect([...mine].every(n => theirs.has(n))).toBe(true);
    }
  });

  it('lays out a chain far deeper than an engine stack, where the recursive walk overflows', () => {
    const levels = 200_000;
    let bottom = node(1);
    for (let d = 1; d < levels; d++) bottom = node(1, [bottom]);

    expect(() => recursiveLayout(bottom)).toThrow(RangeError);   // the walk this replaced

    const flat = layoutFlamegraph(bottom);
    expect(flat.length).toBe(levels);
    expect(flat[levels - 1]._depth).toBe(levels - 1);
    expect(flat[levels - 1]._w).toBe(1);
    expect(subtreeNodes(bottom).size).toBe(levels);
  });
});

async function render(tree: FlamegraphNode) {
  TestBed.configureTestingModule({
    imports: [FlamegraphComponent],
    providers: [
      { provide: ApiService, useValue: { getFlamegraph: () => of({ root: tree, gap: null }) } },
      { provide: LUCIDE_ICONS, multi: true, useValue: new LucideIconProvider(icons) },
    ],
  });
  const fixture = TestBed.createComponent(FlamegraphComponent);
  fixture.componentRef.setInput('traceId', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa');
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  return fixture;
}

/**
 * A TRACE WITH A LOST PARENT (small-fixes 22). The server sent one of the spans whose parent was missing
 * as the whole graph; it sends them all now, under the root or under an empty top, and the graph tells
 * which is which: the empty top is no span, and a dashed bar is not a call of the one above it.
 */
describe('flame graph of a trace with a lost parent', () => {
  const top = (totalMs: number, children: FlamegraphNode[]) =>
    node(totalMs, children, { name: '', service: '', spanId: '', status: 'Unset', kind: 'Unspecified', noRoot: true });
  const orphan = (totalMs: number, name: string, children: FlamegraphNode[] = []) => node(totalMs, children, { name, orphan: true });
  const places = (nodes: FlamegraphNode[]) => nodes.map(n => [n._depth, n._x, n._w]);

  const says = (el: HTMLElement) => ({
    stat:   el.querySelector('.fg-stat')?.textContent,
    bars:   Array.from(el.querySelectorAll<HTMLElement>('.fg-bar')).map(b => [
      b.title, b.querySelector('.fg-label')?.textContent ?? null,
      ['none', 'orphan'].filter(k => b.classList.contains('fg-bar--' + k)).join(' ')]),
    legend: el.querySelector('.fg-legend')!.textContent!.includes('Parent not received'),
  });
  const hover = (fixture: Awaited<ReturnType<typeof render>>, at: number) => {
    const el: HTMLElement = fixture.nativeElement;
    el.querySelectorAll('.fg-bar')[at].dispatchEvent(new MouseEvent('mouseenter'));
    fixture.detectChanges();
    return Array.from(el.querySelector('.fg-tooltip')!.children).map(c => c.textContent!.trim()).join(' ');
  };

  it('without its root: every span under a top that is none, which counts as none and lasted at least', async () => {
    const fixture = await render(top(412.006, [orphan(240, 'CapturePayment', [node(180, [], { name: 'POST' })]), orphan(150, 'SendReceipt')]));
    const el: HTMLElement = fixture.nativeElement;
    const rest = [['CapturePayment · 240.00ms', 'CapturePayment', 'orphan'], ['POST · 180.00ms', 'POST', ''], ['SendReceipt · 150.00ms', 'SendReceipt', 'orphan']];
    expect(says(el)).toEqual({ stat: '3 spans · ≥ 412.01ms', bars: [['No root span · ≥ 412.01ms', 'No root span', 'none'], ...rest], legend: true });
    // The card's figure, cut down, takes the place of the graph's own.
    fixture.componentRef.setInput('extent', '412.00ms');
    fixture.detectChanges();
    expect(says(el)).toEqual({ stat: '3 spans · ≥ 412.00ms', bars: [['No root span · ≥ 412.00ms', 'No root span', 'none'], ...rest], legend: true });
    expect(Array.from(el.querySelectorAll<HTMLElement>('.fg-bar')).map(b => b.style.background.startsWith('var('))).toEqual([true, false, false, false]);
    expect([hover(fixture, 0), hover(fixture, 3)]).toEqual(['No root span ≥ 412.00ms', 'SendReceipt svc 150.00ms total · 0ns self 36.4%']);
  });

  it('with its root: the span stands under it, dashed, and the legend names the mark while one is in view', async () => {
    const fixture = await render(node(184, [node(90, [], { name: 'LoadOrder' }), orphan(40, 'SELECT')], { name: 'GET' }));
    fixture.componentRef.setInput('extent', '999.00ms');   // of no use to a root, which has its own
    fixture.detectChanges();
    const el: HTMLElement = fixture.nativeElement;
    expect(says(el)).toEqual({ stat: '3 spans · 184.00ms', legend: true, bars: [
      ['GET · 184.00ms', 'GET', ''], ['LoadOrder · 90.00ms', 'LoadOrder', ''], ['SELECT · 40.00ms', 'SELECT', 'orphan']] });
    (el.querySelectorAll('.fg-bar')[1] as HTMLElement).click();
    fixture.detectChanges();
    expect(says(el)).toEqual({ stat: '3 spans · 184.00ms', bars: [['LoadOrder · 90.00ms', 'LoadOrder', '']], legend: false });
  });

  it('with every parent: no mark and no word of one', async () => {
    const el: HTMLElement = (await render(node(10, [node(7)]))).nativeElement;
    expect(says(el)).toEqual({ stat: '2 spans · 10.00ms', bars: [['op · 10.00ms', 'op', ''], ['op · 7.00ms', 'op', '']], legend: false });
  });

  it('fits a span longer than the top, which is cut down where a span is rounded', async () => {
    expect(places(layoutFlamegraph(top(150, [orphan(150.001, 'a')])))).toEqual([[0, 0, 1], [1, 0, 1]]);
    expect(places(layoutFlamegraph(top(0, [orphan(0.001, 'a'), orphan(0.0005, 'b')])))).toEqual([[0, 0, 1], [1, 0, 1], [1, 1, 0.5]]);
    const fixture = await render(top(0, [orphan(0.001, 'a')]));
    expect(hover(fixture, 1)).toBe('a svc 1µs total · 0ns self 100.0%');
  });

  it('gives spans that lasted nothing equal shares of a top that lasted nothing', async () => {
    const tree = top(0, [orphan(0, 'a'), orphan(0, 'b')]);
    expect(places(layoutFlamegraph(tree))).toEqual([[0, 0, 1], [1, 0, 0.5], [1, 0.5, 0.5]]);
    expect(hover(await render(tree), 1)).toBe('a svc 0ns total · 0ns self');   // a share of nothing was NaN%
  });

  it('measures a node that lasted something by its own time, and one that lasted nothing by its longest child', async () => {
    expect(places(layoutFlamegraph(node(10, [node(20)])))).toEqual([[0, 0, 1], [1, 0, 2]]);
    // A root of 0 ms beside two spans whose parents were not received: their bars were Infinity% wide.
    const tree = node(0, [orphan(40, 'a'), orphan(20, 'b')]);
    expect(places(layoutFlamegraph(tree))).toEqual([[0, 0, 1], [1, 0, 1], [1, 1, 0.5]]);
    const fixture = await render(tree);
    expect(Array.from(fixture.nativeElement.querySelectorAll('.fg-bar') as NodeListOf<HTMLElement>).map(b => b.style.width)).toEqual(['100%', '100%', '50%']);
    expect(hover(fixture, 2)).toBe('b svc 20.00ms total · 0ns self 50.0%');
    // Inside a longer trace such a node has no width, and neither has what is under it.
    expect(places(layoutFlamegraph(node(10, [node(0, [node(4), node(0)])])))).toEqual([[0, 0, 1], [1, 0, 0], [2, 0, 0], [2, 0, 0]]);
    // Nothing lasted: equal shares, under a root as under the empty top.
    expect(places(layoutFlamegraph(node(0, [node(0), node(0)])))).toEqual([[0, 0, 1], [1, 0, 0.5], [1, 0.5, 0.5]]);
  });
});

describe('flame graph cut node', () => {
  it('is marked: its bar, its title, the hover tooltip, a toolbar note and the legend — and nothing else is', async () => {
    const cut  = node(6, [], { name: 'deepest-sent', truncated: true });
    const tree = node(10, [node(7, [cut]), node(2)]);
    const fixture = await render(tree);
    const el: HTMLElement = fixture.nativeElement;

    const bars = el.querySelectorAll<HTMLElement>('.fg-bar');
    expect(bars.length).toBe(4);
    const cutBars = el.querySelectorAll<HTMLElement>('.fg-bar--cut');
    expect(cutBars.length).toBe(1);
    expect(cutBars[0].title).toContain('deepest-sent');
    expect(cutBars[0].title).toContain(CUT_NOTE);
    for (const b of Array.from(bars)) if (b !== cutBars[0]) expect(b.title).not.toContain(CUT_NOTE);

    expect(el.querySelector('.fg-cut-note')?.textContent).toContain('1 branch cut');
    expect(el.querySelector('.fg-legend')?.textContent).toContain('Cut');

    cutBars[0].dispatchEvent(new MouseEvent('mouseenter'));
    fixture.detectChanges();
    expect(el.querySelector('.fg-tt-cut')?.textContent).toContain(CUT_NOTE);
  });

  it('counts the cut nodes in view: zoomed into a subtree without one, it says nothing is missing', async () => {
    const cut  = node(6, [], { name: 'deepest-sent', truncated: true });
    const tree = node(10, [node(7, [cut], { name: 'with-cut' }), node(2, [], { name: 'without-cut' })]);
    const fixture = await render(tree);
    const el: HTMLElement = fixture.nativeElement;
    const bar = (name: string) =>
      Array.from(el.querySelectorAll<HTMLElement>('.fg-bar')).find(b => b.title.startsWith(name + ' '))!;

    bar('without-cut').click();   // zoom into the subtree with no cut node
    fixture.detectChanges();
    expect(el.querySelectorAll('.fg-bar').length).toBe(1);
    expect(el.querySelector('.fg-cut-note')).toBeNull();
    expect(el.querySelector('.fg-legend')?.textContent).not.toContain('Cut');

    (el.querySelector('.fg-btn') as HTMLElement).click();   // reset
    fixture.detectChanges();
    bar('with-cut').click();      // and into the one that holds it
    fixture.detectChanges();
    expect(el.querySelectorAll('.fg-bar').length).toBe(2);
    expect(el.querySelector('.fg-cut-note')?.textContent).toContain('1 branch cut');
  });

  it('says nothing when no node was cut', async () => {
    const fixture = await render(node(10, [node(4), node(5, [node(1)])]));
    const el: HTMLElement = fixture.nativeElement;
    expect(el.querySelectorAll('.fg-bar').length).toBe(4);
    expect(el.querySelector('.fg-bar--cut')).toBeNull();
    expect(el.querySelector('.fg-cut-note')).toBeNull();
    expect(el.querySelector('.fg-legend')?.textContent).not.toContain('Cut');
  });
});

/**
 * A ZOOM INSIDE A ZOOMED VIEW (#94, from the #106 review). The zoomed view drew re-scaled COPIES
 * of the focused subtree's nodes, and a click on a bar focused whatever object the bar was drawn
 * from — inside a zoom, a copy, whose x, width and depth were already relative to the first zoom.
 * Applied to the full layout, they put the second zoom's bars at the wrong offset, or off the
 * canvas.
 */
describe('flame graph zoom', () => {
  /**
   *   root 16 ┬ e 8
   *           └ a 8 ┬ d 4
   *                 └ b 4 ┬ c 2
   *                       └ f 1
   *
   * Durations in powers of two, so every fraction of the layout is exact. `cut` names the nodes
   * the server marked `truncated` (all of them leaves, as a cut node is sent).
   */
  function zoomTree(cut: readonly string[] = []): FlamegraphNode {
    const n = (name: string, totalMs: number, children: FlamegraphNode[] = []) =>
      node(totalMs, children, cut.includes(name) ? { name, truncated: true } : { name });
    return n('root', 16, [n('e', 8), n('a', 8, [n('d', 4), n('b', 4, [n('c', 2), n('f', 1)])])]);
  }

  /** The bar drawn for the node named `name`: its title starts with the name. */
  const bar = (el: HTMLElement, name: string) =>
    Array.from(el.querySelectorAll<HTMLElement>('.fg-bar'))
      .find(b => b.title.startsWith(name + ' '))!;

  /** Every bar drawn, by node name: [left %, width %, top px]. */
  function geometry(el: HTMLElement): Record<string, [number, number, number]> {
    const out: Record<string, [number, number, number]> = {};
    for (const b of Array.from(el.querySelectorAll<HTMLElement>('.fg-bar'))) {
      const name = b.title.split(' ')[0];
      out[name] = [parseFloat(b.style.left), parseFloat(b.style.width), parseFloat(b.style.top)];
    }
    return out;
  }

  const WHOLE = {
    root: [0, 100, 0], e: [0, 50, 20], a: [50, 50, 20], d: [50, 25, 40], b: [75, 25, 40],
    c: [75, 12.5, 60], f: [87.5, 6.25, 60],
  };

  it('zooms into the node clicked inside a zoomed view: full width on the top row, its subtree at its own offsets', async () => {
    const fixture = await render(zoomTree());
    const el: HTMLElement = fixture.nativeElement;
    expect(geometry(el)).toEqual(WHOLE);

    bar(el, 'a').click();
    fixture.detectChanges();
    expect(geometry(el)).toEqual({
      a: [0, 100, 0], d: [0, 50, 20], b: [50, 50, 20], c: [50, 25, 40], f: [75, 12.5, 40],
    });

    bar(el, 'b').click();         // a bar of the zoomed view
    fixture.detectChanges();
    expect(geometry(el)).toEqual({ b: [0, 100, 0], c: [0, 50, 20], f: [50, 25, 20] });
    expect(el.querySelector<HTMLElement>('.fg-bar--focused')?.title).toMatch(/^b /);

    bar(el, 'f').click();         // and once more
    fixture.detectChanges();
    expect(geometry(el)).toEqual({ f: [0, 100, 0] });
  });

  it('shows the whole tree again on a second click on the focused bar, or on Reset zoom — from a zoom inside a zoom too', async () => {
    const fixture = await render(zoomTree());
    const el: HTMLElement = fixture.nativeElement;
    const zoomAThenB = () => {
      bar(el, 'a').click();
      fixture.detectChanges();
      bar(el, 'b').click();
      fixture.detectChanges();
      expect(Object.keys(geometry(el))).toEqual(['b', 'c', 'f']);
    };

    zoomAThenB();
    bar(el, 'b').click();         // the focused bar again
    fixture.detectChanges();
    expect(geometry(el)).toEqual(WHOLE);
    expect(el.querySelector('.fg-btn')).toBeNull();

    zoomAThenB();
    (el.querySelector('.fg-btn') as HTMLElement).click();   // Reset zoom
    fixture.detectChanges();
    expect(geometry(el)).toEqual(WHOLE);
    expect(el.querySelector('.fg-bar--focused')).toBeNull();
  });

  it('after a zoom inside a zoom, the tooltip and the cut note are about the bars in view', async () => {
    const fixture = await render(zoomTree(['e', 'd', 'f']));
    const el: HTMLElement = fixture.nativeElement;
    const note = () => el.querySelector('.fg-cut-note')?.textContent ?? '';
    expect(note()).toContain('3 branches cut');

    bar(el, 'a').click();
    fixture.detectChanges();
    expect(note()).toContain('2 branches cut');   // d and f; e is outside a

    bar(el, 'b').click();
    fixture.detectChanges();
    expect(note()).toContain('1 branch cut');     // f alone

    bar(el, 'f').dispatchEvent(new MouseEvent('mouseenter'));
    fixture.detectChanges();
    expect(el.querySelector('.fg-tooltip strong')?.textContent).toBe('f');
    expect(el.querySelector('.fg-tt-dur')?.textContent).toContain('1.00ms total');
    expect(el.querySelector('.fg-tt-cut')?.textContent).toContain(CUT_NOTE);

    bar(el, 'c').dispatchEvent(new MouseEvent('mouseenter'));
    fixture.detectChanges();
    expect(el.querySelector('.fg-tooltip strong')?.textContent).toBe('c');
    expect(el.querySelector('.fg-tt-cut')).toBeNull();
  });

  it('does not zoom into a bar of zero width: a span the server rounded to 0 ms has nothing to stretch', async () => {
    const tree = node(16, [node(0, [], { name: 'z' }), node(16, [], { name: 'a' })], { name: 'root' });
    const fixture = await render(tree);
    const el: HTMLElement = fixture.nativeElement;
    const whole = geometry(el);
    expect(whole['z']).toEqual([0, 0.05, 20]);    // drawn as the minimum sliver, so it can be clicked

    bar(el, 'z').click();
    fixture.detectChanges();
    expect(geometry(el)).toEqual(whole);
    expect(el.querySelector('.fg-btn')).toBeNull();
  });

  it('zooms into a child longer than a 0 ms root: its width was infinite, and the click did nothing (#118 review N1)', async () => {
    const tree = node(0, [node(5, [node(2.5, [], { name: 'g' })], { name: 'c' })], { name: 'root' });
    const fixture = await render(tree);
    const el: HTMLElement = fixture.nativeElement;
    expect(geometry(el)).toEqual({ root: [0, 100, 0], c: [0, 100, 20], g: [0, 50, 40] });

    bar(el, 'c').click();
    fixture.detectChanges();
    expect(geometry(el)).toEqual({ c: [0, 100, 0], g: [0, 50, 20] });
  });

  it('zooms by the node itself: an id-less span elsewhere in the trace stays out (#118 ultrareview)', async () => {
    // The empty span id repeats — the server dedupes only non-empty ids — so x and y share one.
    const idless = { spanId: '0000000000000000' };
    const tree = node(16, [
      node(8, [node(4, [], { ...idless, name: 'x' })], { name: 'a' }),
      node(8, [node(4, [], { ...idless, name: 'y' })], { name: 'b' }),
    ], { name: 'root' });
    const warn = vi.spyOn(console, 'warn');
    try {
      const fixture = await render(tree);
      const el: HTMLElement = fixture.nativeElement;
      const drawn = () => Object.keys(geometry(el));
      const focusedBars = () =>
        Array.from(el.querySelectorAll<HTMLElement>('.fg-bar--focused')).map(b => b.title.split(' ')[0]);

      bar(el, 'a').click();
      fixture.detectChanges();
      expect(drawn()).toEqual(['a', 'x']);

      bar(el, 'x').click();
      fixture.detectChanges();
      expect(drawn()).toEqual(['x']);
      expect(focusedBars()).toEqual(['x']);

      bar(el, 'x').click();         // the focused bar again: back to the whole tree
      fixture.detectChanges();
      expect(drawn()).toEqual(['root', 'a', 'x', 'b', 'y']);
      expect(focusedBars()).toEqual([]);

      bar(el, 'y').click();
      fixture.detectChanges();
      expect(drawn()).toEqual(['y']);
      expect(focusedBars()).toEqual(['y']);

      // Two bars with one track key make Angular warn (NG0955) and mis-pair their elements.
      expect(warn.mock.calls.filter(c => String(c[0]).includes('NG0955'))).toEqual([]);
    } finally {
      warn.mockRestore();
    }
  });

  it('draws, after any chain of zooms, the clicked node\'s subtree as that subtree\'s own flame graph', async () => {
    const tree = randomTree(11, 400);
    const flat = layoutFlamegraph(tree);
    for (const n of flat) n.name = n.spanId;      // bars are found by name; these ids are unique

    // The path from the root to the deepest node: one click per level, each inside the last zoom.
    const parentOf = new Map<FlamegraphNode, FlamegraphNode>();
    for (const n of flat) for (const c of n.children) parentOf.set(c, n);
    let deepest = tree;
    for (const n of flat) if (n._depth! > deepest._depth!) deepest = n;
    const path: FlamegraphNode[] = [];
    for (let n = deepest; n !== tree; n = parentOf.get(n)!) path.unshift(n);
    expect(path.length).toBeGreaterThan(4);

    const fixture = await render(tree);
    const el: HTMLElement = fixture.nativeElement;
    for (const focus of path) {
      bar(el, focus.name).click();
      fixture.detectChanges();
      const own = layoutFlamegraph(cloneTree(focus));   // the subtree laid out as a tree of its own
      const drawn = geometry(el);
      expect(Object.keys(drawn).sort()).toEqual(own.map(n => n.name).sort());
      for (const n of own) {
        const [left, width, top] = drawn[n.name];
        expect(left).toBeCloseTo(n._x! * 100, 4);
        expect(width).toBeCloseTo(Math.max(0.05, n._w! * 100), 4);
        expect(top).toBe(n._depth! * 20);
      }
    }
  });
});
