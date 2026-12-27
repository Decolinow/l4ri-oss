/** The audio the voice hub takes: mono, 16-bit little-endian PCM, sent as base64 by the JSON protocol. */

export function toPcm16(samples: Float32Array, fromRate: number, toRate: number): Uint8Array {
  const step = fromRate / toRate;
  const length = Math.floor(samples.length / step);
  const bytes = new Uint8Array(length * 2);
  const view = new DataView(bytes.buffer);
  for (let index = 0; index < length; index += 1) {
    // The mean of the samples each output sample stands for, which also keeps high sounds from folding back.
    const start = Math.floor(index * step);
    const end = Math.max(start + 1, Math.floor((index + 1) * step));
    let sum = 0;
    for (let source = start; source < end; source += 1) sum += samples[source];
    const value = Math.max(-1, Math.min(1, sum / (end - start)));
    view.setInt16(index * 2, value < 0 ? value * 0x8000 : value * 0x7fff, true);
  }
  return bytes;
}

export function toBase64(parts: readonly Uint8Array[]): string {
  let binary = '';
  for (const part of parts) {
    for (let index = 0; index < part.length; index += 1) binary += String.fromCharCode(part[index]);
  }
  return btoa(binary);
}
