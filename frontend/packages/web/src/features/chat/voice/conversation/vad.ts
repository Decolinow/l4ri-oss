/** Voice activity detection by energy: what starts and ends an utterance. Pure, so that it can be tested frame by frame. */

export interface VadOptions {
  /** Silence that ends an utterance. */
  silenceMs: number;
  /** Voice needed before it counts, so that a click or a cough does not. */
  onsetMs?: number;
  /** The lowest level ever taken as voice (RMS, 0 to 1). */
  minLevel?: number;
  /** How far above the background noise the voice has to be. */
  ratio?: number;
}

export type VadEvent =
  | { type: 'start' }
  /** `silenceMs` is how long the person had been quiet when the end was decided. */
  | { type: 'end'; silenceMs: number };

export function rms(samples: Float32Array): number {
  let sum = 0;
  for (let index = 0; index < samples.length; index += 1) sum += samples[index] * samples[index];
  return samples.length ? Math.sqrt(sum / samples.length) : 0;
}

export function createVad({ silenceMs, onsetMs = 150, minLevel = 0.015, ratio = 3 }: VadOptions) {
  let noise = minLevel / ratio;
  let speaking = false;
  let loud = 0;
  let quiet = 0;

  const reset = () => {
    speaking = false;
    loud = 0;
    quiet = 0;
  };

  return {
    get speaking() { return speaking; },
    reset,
    /** `boost` raises the bar, for while the assistant's own voice may reach the microphone. */
    push(level: number, durationMs: number, boost = 1): VadEvent | null {
      const voiced = level >= Math.max(minLevel, noise * ratio) * boost;
      if (!speaking) {
        if (voiced) {
          loud += durationMs;
          if (loud < onsetMs) return null;
          speaking = true;
          quiet = 0;
          return { type: 'start' };
        }
        loud = 0;
        noise += (level - noise) * 0.05;
        return null;
      }
      quiet = voiced ? 0 : quiet + durationMs;
      if (quiet < silenceMs) return null;
      const waited = quiet;
      reset();
      return { type: 'end', silenceMs: waited };
    },
  };
}
