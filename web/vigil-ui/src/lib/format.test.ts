import { describe, expect, it } from 'vitest';
import { tokens, usd, usdDecimals, usdExact } from './format';

describe('usage formats', () => {
  it('groups token counts', () => {
    expect(tokens(45917)).toBe('45,917');
    expect(tokens(0)).toBe('0');
    expect(tokens(null)).toBe('0');
  });

  it('shows cents, and four decimals for an amount below a cent', () => {
    expect(usd(0)).toBe('$0.00');
    expect(usd(0.00853375)).toBe('$0.0085');
    expect(usd(0.07475625)).toBe('$0.07');
    expect(usd(1234.5)).toBe('$1,234.50');
  });

  it('uses one precision for a column: four decimals for all when any amount is below a cent', () => {
    const column = [0.02925125, 0.00853375, 0.0024, 0];
    const decimals = usdDecimals([...column, 0.07475625]);
    expect(decimals).toBe(4);
    expect(column.map((amount) => usd(amount, decimals))).toEqual(['$0.0293', '$0.0085', '$0.0024', '$0.0000']);
    expect(usd(0.07475625, decimals)).toBe('$0.0748');
    expect(usdDecimals([0.15, 2.5, 0])).toBe(2);
    expect(usdDecimals([])).toBe(2);
  });

  it('never shows a non-zero amount as zero', () => {
    expect(usd(0.00004, 4)).toBe('<$0.0001');
    expect(usd(0.00005, 4)).toBe('$0.0001');
    expect(usd(0.004, 2)).toBe('<$0.01');
    expect(usd(0.0000001)).toBe('<$0.0001');
  });

  it('keeps the recorded amount in full for the tooltip', () => {
    expect(usdExact(0.00853375)).toBe('$0.00853375');
  });
});
