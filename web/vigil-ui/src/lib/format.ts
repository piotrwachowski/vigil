/** Display vocabulary: the wire values (snake_case, ids) as analysts read them. */

const agentNames: Record<string, string> = {
  soc_manager: 'SOC manager',
  threat_intel: 'Threat intel',
  risk_assessment: 'Risk assessment',
  ioc_enrichment: 'IOC enrichment',
};

/** `threat_intel` → "Threat intel". */
export function agentName(agent: string): string {
  if (agentNames[agent]) return agentNames[agent];
  const words = agent.replace(/[_-]+/g, ' ').trim();
  return words.charAt(0).toUpperCase() + words.slice(1);
}

const actionVerbs: Record<string, string> = {
  isolate_host: 'Isolate host',
  disable_account: 'Disable account',
  block_ip: 'Block IP',
};

export function actionName(kind: string): string {
  return actionVerbs[kind] ?? agentName(kind);
}

export function percent(confidence: number | null | undefined): string {
  return confidence === null || confidence === undefined ? '' : `${Math.round(confidence * 100)}%`;
}

/** "in 3 h 58 min", "12 min ago"; relative to `now` so recorded runs render the same every time. */
export function relative(iso: string | null | undefined, now: Date): string {
  if (!iso) return '';
  const minutes = Math.round((Date.parse(iso) - now.getTime()) / 60000);
  const span = Math.abs(minutes);
  const text = span < 1 ? 'less than a minute' : span < 60 ? `${span} min` : `${Math.floor(span / 60)} h ${span % 60} min`;
  if (span < 1) return minutes >= 0 ? 'now' : 'just now';
  return minutes >= 0 ? `in ${text}` : `${text} ago`;
}

export function clock(iso: string | null | undefined): string {
  if (!iso) return '';
  return new Date(iso).toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit', second: '2-digit' });
}

export function count(n: number, one: string, many = `${one}s`): string {
  return `${n} ${n === 1 ? one : many}`;
}

/** "42 s", "3 min 05 s", "1 h 12 min": agent run durations, read in a column. */
export function duration(ms: number): string {
  const seconds = Math.max(0, Math.round(ms / 1000));
  if (seconds < 60) return `${seconds} s`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return `${minutes} min ${String(seconds % 60).padStart(2, '0')} s`;
  return `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, '0')} min`;
}

const grouped = new Intl.NumberFormat('en-US');
const dollars = [2, 4].map((digits) => new Intl.NumberFormat('en-US', { minimumFractionDigits: digits, maximumFractionDigits: digits }));

/** 45917 → "45,917": token counts, read in a column. */
export function tokens(n: number | null | undefined): string {
  return grouped.format(n ?? 0);
}

/**
 * Decimals for US dollar amounts shown together (a table column with its total): cents, unless an amount is below a
 * cent, then four decimals for all of them. One precision per column keeps amounts aligned and comparable; model calls
 * often cost fractions of a cent, which cents would show as zero.
 */
export function usdDecimals(amounts: Iterable<number | null | undefined>): 2 | 4 {
  for (const amount of amounts) {
    if (amount && amount > 0 && amount < 0.01) return 4;
  }
  return 2;
}

/**
 * US dollars at `decimals` (by default chosen for this amount alone): "$1,234.50", "$0.0748". A non-zero amount too
 * small to show is "<$0.0001" (or "<$0.01"), never zero.
 */
export function usd(amount: number | null | undefined, decimals: 2 | 4 = usdDecimals([amount])): string {
  const value = amount ?? 0;
  const smallest = decimals === 4 ? 0.0001 : 0.01;
  if (value > 0 && value < smallest / 2) return `<$${smallest.toFixed(decimals)}`;
  return `$${dollars[decimals === 4 ? 1 : 0].format(value)}`;
}

/** The recorded amount in full (eight decimals), for a tooltip next to a rounded {@link usd}. */
export function usdExact(amount: number | null | undefined): string {
  return `$${(amount ?? 0).toFixed(8)}`;
}
