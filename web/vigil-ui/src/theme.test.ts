import { describe, expect, it } from 'vitest';
import css from './index.css?raw';

// Contrast floors of the visual system, asserted on the real tokens in index.css for both themes:
// WCAG 2.2 AA ratios (the compliance gate) and APCA Lc (the design target; WCAG 2 misjudges dark themes).

type Rgb = [number, number, number];

function block(selector: string): Record<string, string> {
  const start = css.indexOf(`${selector} {`);
  const body = css.slice(start, css.indexOf('}', start));
  return Object.fromEntries([...body.matchAll(/--([\w-]+):\s*([^;]+);/g)].map((m) => [m[1], m[2].trim()]));
}

const light = block(':root');
const dark = { ...light, ...block('.dark') };

/** OKLCH → linear sRGB (Björn Ottosson's OKLab), clamped to the gamut. */
function linear(value: string): Rgb {
  const m = /^oklch\(([\d.]+) ([\d.]+) ([\d.]+)\)$/.exec(value);
  if (!m) throw new Error(`Not an oklch() token: ${value}`);
  const [L, C, h] = [Number(m[1]), Number(m[2]), (Number(m[3]) * Math.PI) / 180];
  const a = C * Math.cos(h);
  const b = C * Math.sin(h);
  const l = (L + 0.3963377774 * a + 0.2158037573 * b) ** 3;
  const mm = (L - 0.1055613458 * a - 0.0638541728 * b) ** 3;
  const s = (L - 0.0894841775 * a - 1.291485548 * b) ** 3;
  const clamp = (v: number) => Math.min(1, Math.max(0, v));
  return [
    clamp(4.0767416621 * l - 3.3077115913 * mm + 0.2309699292 * s),
    clamp(-1.2684380046 * l + 2.6097574011 * mm - 0.3413193965 * s),
    clamp(-0.0041960863 * l - 0.7034186147 * mm + 1.707614701 * s),
  ];
}

const encode = (v: number) => (v <= 0.0031308 ? 12.92 * v : 1.055 * v ** (1 / 2.4) - 0.055);

function wcag(fg: string, bg: string): number {
  const lum = ([r, g, b]: Rgb) => 0.2126 * r + 0.7152 * g + 0.0722 * b;
  const [a, b] = [lum(linear(fg)), lum(linear(bg))];
  return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
}

/** APCA 0.0.98G-4g Lc (absolute value). */
function apca(fg: string, bg: string): number {
  const y = (rgb: Rgb) => {
    const [r, g, b] = rgb.map(encode);
    const value = 0.2126729 * r ** 2.4 + 0.7151522 * g ** 2.4 + 0.072175 * b ** 2.4;
    return value < 0.022 ? value + (0.022 - value) ** 1.414 : value;
  };
  const [text, back] = [y(linear(fg)), y(linear(bg))];
  if (Math.abs(back - text) < 0.0005) return 0;
  const sapc = back > text ? (back ** 0.56 - text ** 0.57) * 1.14 : (back ** 0.65 - text ** 0.62) * 1.14;
  const out = Math.abs(sapc) < 0.1 ? 0 : sapc > 0 ? sapc - 0.027 : sapc + 0.027;
  return Math.abs(out * 100);
}

type Pair = { fg: string; bg: string; ratio: number; lc?: number; why: string };

const pairs: Pair[] = [
  { fg: 'foreground', bg: 'background', ratio: 7, lc: 75, why: 'body text' },
  { fg: 'foreground', bg: 'card', ratio: 7, lc: 75, why: 'body text on panels' },
  { fg: 'muted-foreground', bg: 'card', ratio: 4.5, lc: 60, why: 'secondary text' },
  { fg: 'muted-foreground', bg: 'background', ratio: 4.5, lc: 60, why: 'secondary text on canvas' },
  { fg: 'muted-foreground', bg: 'muted', ratio: 4.5, why: 'secondary text on muted fills (tab bars, avatars)' },
  { fg: 'primary-foreground', bg: 'primary', ratio: 4.5, why: 'primary button label' },
  { fg: 'primary', bg: 'card', ratio: 4.5, why: 'links and focus ring' },
  { fg: 'attention', bg: 'attention-tint', ratio: 4.5, why: '"needs you" chip' },
  { fg: 'attention', bg: 'card', ratio: 4.5, why: 'attention text' },
  { fg: 'danger-text', bg: 'danger-tint', ratio: 4.5, why: 'refused or failed chip' },
  { fg: 'running', bg: 'card', ratio: 4.5, why: 'running and approved text' },
  { fg: 'benign', bg: 'card', ratio: 4.5, why: 'benign verdict text' },
  { fg: 'undetermined', bg: 'card', ratio: 4.5, why: 'inconclusive verdict text' },
  { fg: 'input', bg: 'card', ratio: 3, why: 'form field boundary (WCAG 1.4.11)' },
  { fg: 'attention-mark', bg: 'card', ratio: 3, why: 'attention glyphs and dashed lines (1.4.11)' },
  { fg: 'danger', bg: 'card', ratio: 3, why: 'danger glyphs' },
  { fg: 'sev-critical', bg: 'card', ratio: 3, why: 'severity mark' },
  { fg: 'sev-high', bg: 'card', ratio: 3, why: 'severity mark' },
  { fg: 'sev-medium', bg: 'card', ratio: 3, why: 'severity mark' },
  { fg: 'sev-low', bg: 'card', ratio: 3, why: 'severity mark' },
  { fg: 'sev-info', bg: 'card', ratio: 3, why: 'severity mark' },
];

describe.each([
  ['Ledger (light)', light],
  ['Graphite night (dark)', dark],
])('%s theme contrast', (_, tokens) => {
  it.each(pairs)('$fg on $bg: $why', ({ fg, bg, ratio, lc }) => {
    expect(wcag(tokens[fg], tokens[bg]), 'WCAG 2.2 ratio').toBeGreaterThanOrEqual(ratio);
    if (lc !== undefined) expect(apca(tokens[fg], tokens[bg]), 'APCA Lc').toBeGreaterThanOrEqual(lc);
  });

  it("keeps shadcn's neutral greys: colour is only for meaning", () => {
    for (const name of ['background', 'card', 'foreground', 'muted-foreground', 'primary', 'accent', 'surface']) {
      const chroma = Number(/^oklch\([\d.]+ ([\d.]+)/.exec(tokens[name])?.[1]);
      expect(chroma, name).toBe(0);
    }
  });
});

describe('type scale', () => {
  it('sets nothing below 12px in the product code', () => {
    const sources = import.meta.glob('./**/*.tsx', { eager: true, query: '?raw', import: 'default' }) as Record<string, string>;
    for (const [path, source] of Object.entries(sources)) {
      expect(source, path).not.toMatch(/text-\[(0\.[0-6]\d*rem|[0-9]px|1[01]px)\]/);
    }
  });
});
