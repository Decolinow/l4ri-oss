/** How long a text waits for the chat: longer than opening the screen takes, short enough not to show up later by surprise. */
const PENDING_MS = 30_000;

let pending: { text: string; at: number } | null = null;
let listener: ((text: string) => void) | null = null;

/**
 * Writes `text` in the chat composer for the person to read and send; nothing is sent. Call it before or after navigating to
 * the chat: an open chat takes it at once, otherwise the next one that opens does. A message already being written is kept.
 * The text is held in memory only, never in the address.
 */
export function prefillChatComposer(text: string): void {
  if (listener) listener(text);
  else pending = { text, at: Date.now() };
}

/** For the chat screen: receives the waiting text, if any, and every later one until the returned function is called. */
export function subscribeComposerPrefill(receive: (text: string) => void): () => void {
  listener = receive;
  const waiting = pending;
  pending = null;
  if (waiting && Date.now() - waiting.at <= PENDING_MS) receive(waiting.text);
  return () => {
    if (listener === receive) listener = null;
  };
}
