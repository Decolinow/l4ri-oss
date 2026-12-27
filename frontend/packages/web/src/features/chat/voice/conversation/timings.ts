/**
 * The voice timings measured in this browser. The server publishes its own as metrics but offers no reading of them, so the
 * panel summarizes what this browser received.
 */
const KEY = 'lari.voice.timings';
const KEPT = 500;

export interface VoiceTiming {
  stage: string;
  engine: string;
  ms: number;
}

export function readTimings(): VoiceTiming[] {
  try {
    const stored: unknown = JSON.parse(window.localStorage.getItem(KEY) ?? '[]');
    return Array.isArray(stored) ? stored as VoiceTiming[] : [];
  } catch {
    return [];
  }
}

export function recordTiming(timing: VoiceTiming): void {
  try {
    window.localStorage.setItem(KEY, JSON.stringify([...readTimings(), timing].slice(-KEPT)));
  } catch {
    // Without storage there is only no summary.
  }
}

export function clearTimings(): void {
  window.localStorage.removeItem(KEY);
}

const percentile = (sorted: number[], share: number) => sorted[Math.max(0, Math.ceil(share * sorted.length) - 1)];

export function summarizeTimings(timings: readonly VoiceTiming[]) {
  const groups = new Map<string, VoiceTiming[]>();
  for (const timing of timings) {
    const key = `${timing.stage}|${timing.engine}`;
    groups.set(key, [...(groups.get(key) ?? []), timing]);
  }
  return [...groups.entries()].map(([key, items]) => {
    const sorted = items.map((item) => item.ms).sort((a, b) => a - b);
    return { key, stage: items[0].stage, engine: items[0].engine, count: sorted.length, p50: percentile(sorted, 0.5), p95: percentile(sorted, 0.95) };
  }).sort((a, b) => a.key.localeCompare(b.key));
}
