// A spoken segment arrives as base64. It is played from a blob: address: the content policy of a page that serves the chat
// allows "media-src 'self' blob:", which refuses a data: address.
const urls = new WeakMap<HTMLAudioElement, string>();

export function segmentAudio(segment: { audio: string; contentType: string }): HTMLAudioElement {
  const binary = window.atob(segment.audio);
  const bytes = new Uint8Array(binary.length);
  for (let index = 0; index < binary.length; index += 1) bytes[index] = binary.charCodeAt(index);
  const url = URL.createObjectURL(new Blob([bytes], { type: segment.contentType }));
  const audio = new Audio(url);
  urls.set(audio, url);
  return audio;
}

/** Stops the sound and frees its address. */
export function dropAudio(audio: HTMLAudioElement | null | undefined): void {
  if (!audio) return;
  audio.pause();
  const url = urls.get(audio);
  if (!url) return;
  urls.delete(audio);
  URL.revokeObjectURL(url);
}
