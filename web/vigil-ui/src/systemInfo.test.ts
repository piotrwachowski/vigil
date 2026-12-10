import { describe, expect, it } from 'vitest';
import { describeSystem } from './systemInfo';

describe('describeSystem', () => {
  it('drops the source revision suffix from the version', () => {
    expect(describeSystem({ service: 'Vigil.Api', version: '1.0.0+abc123' })).toBe('Vigil.Api 1.0.0');
  });

  it('keeps a plain version', () => {
    expect(describeSystem({ service: 'Vigil.Api', version: '1.0.0' })).toBe('Vigil.Api 1.0.0');
  });
});
