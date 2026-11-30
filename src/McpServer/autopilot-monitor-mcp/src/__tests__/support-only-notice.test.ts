import { describe, it, expect } from 'vitest';
import { supportOnlyNotice } from '../tools/shared.js';

describe('supportOnlyNotice — detection-improvement opt-out on a session read', () => {
  it('leads the result with the notice when the backend marks the tenant', () => {
    const result = { ...supportOnlyNotice({ tenantDetectionImprovementOptOut: true }), session: {} };

    expect(Object.keys(result)[0]).toBe('notice');
    expect(result.notice).toContain('Support only');
  });

  it('adds nothing for an unmarked session', () => {
    expect(supportOnlyNotice({})).toEqual({});
    expect(supportOnlyNotice({ tenantDetectionImprovementOptOut: false })).toEqual({});
    expect(supportOnlyNotice(null)).toEqual({});
  });
});
