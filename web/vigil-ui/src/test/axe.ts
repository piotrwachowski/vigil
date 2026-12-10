import axe from 'axe-core';
import { expect } from 'vitest';

/**
 * The accessibility check: zero serious or critical axe violations (WCAG 2.0–2.2 A/AA rules) in what is on
 * screen. Failures name the rule and the offending elements.
 */
export async function expectNoSeriousViolations(root: Element = document.body) {
  // Measure settled colours: recalculate styles so pending transitions start (a button fading in from disabled, a
  // theme switch), then let them finish.
  const frame = () => new Promise((resolve) => requestAnimationFrame(() => resolve(undefined)));
  void getComputedStyle(root).color;
  await frame();
  await frame();
  await Promise.all(document.getAnimations().map((animation) => animation.finished.catch(() => undefined)));
  const results = await axe.run(root, {
    runOnly: { type: 'tag', values: ['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa'] },
    resultTypes: ['violations'],
  });
  // axe memoizes computed values between runs in one page; a later test (another theme) must not see them.
  axe.teardown();
  const serious = results.violations
    .filter((v) => v.impact === 'serious' || v.impact === 'critical')
    .map((v) => `${v.id} (${v.impact}): ${v.help}\n    ${v.nodes.slice(0, 4).map((n) => `${n.target.join(' ')}: ${n.failureSummary?.split('\n').slice(1).join(' ')}`).join('\n    ')}`);
  expect(serious, serious.join('\n')).toEqual([]);
}
