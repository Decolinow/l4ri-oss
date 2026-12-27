/**
 * The hand-over from the OAuth callback page to the MCP servers screen. The callback page ends with a navigation, so the
 * outcome travels in session storage for one read. It holds a sentence for the person, never a code, a state or a token.
 */
const KEY = 'lari.mcpOAuthResult';
const PERSONAL_KEY = 'lari.mcpOAuthPersonal';

/**
 * Says, before the browser leaves, whether the sign-in was started from the person's own connections: the callback page then
 * posts to the personal route (which needs no integration permission) and goes back to Preferences.
 */
export function rememberPersonalSignIn(personal: boolean): void {
  try {
    if (personal) sessionStorage.setItem(PERSONAL_KEY, '1');
    else sessionStorage.removeItem(PERSONAL_KEY);
  } catch {
    // Storage can be blocked; the administration route is then used.
  }
}

export function isPersonalSignIn(): boolean {
  try {
    return sessionStorage.getItem(PERSONAL_KEY) === '1';
  } catch {
    return false;
  }
}

export interface McpOAuthResult {
  message: string;
}

export function storeMcpOAuthResult(result: McpOAuthResult): void {
  try {
    sessionStorage.setItem(KEY, JSON.stringify(result));
  } catch {
    // Storage can be blocked; the screen then simply opens without the message.
  }
}

/** Reads the result left by the callback page without removing it (a render may run twice), or returns null. */
export function peekMcpOAuthResult(): McpOAuthResult | null {
  try {
    const text = sessionStorage.getItem(KEY);
    if (!text) return null;
    const value = JSON.parse(text) as { message?: unknown };
    return typeof value.message === 'string' && value.message ? { message: value.message } : null;
  } catch {
    return null;
  }
}

/** Removes the result once the screen has shown it. */
export function clearMcpOAuthResult(): void {
  try {
    sessionStorage.removeItem(KEY);
  } catch {
    // Nothing to remove.
  }
}
