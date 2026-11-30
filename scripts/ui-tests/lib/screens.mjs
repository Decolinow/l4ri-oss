// The screens of the console as a scenario sees them: the list derived from the source, the real ids that fill the parameters of a route (a chat
// session, a run), and a loop that opens each screen and hands it to a callback.
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { listScreens, resolvePath } from './routes.mjs';
import { openPath } from './ui.mjs';

const ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..', '..');

/** Screens that do not open on a heading: the sign-in return of an OAuth connection shows its own message when it is opened without a code. */
export const SPECIAL = {
  'admin-oauth-mcp-callback': { text: /connection was not completed/i, reason: 'opened without an authorization code it explains that the connection was not completed' }
};

export const allScreens = (root = ROOT) => listScreens(root);

/** Real ids for the route parameters: the newest chat session and run of the signed-in account. */
export async function screenParams(client) {
  const rows = (response) => (Array.isArray(response.json) ? response.json : response.json?.items ?? []);
  const sessions = rows(await client.get('/api/lari/sessions'));
  const runs = rows(await client.get('/api/lari/runs?limit=5'));
  return { sessionId: sessions[0]?.id ?? null, runId: runs[0]?.runId ?? runs[0]?.id ?? null };
}

/** Opens every screen in turn: `visit(screen, path, state)` runs after the screen settled; screens whose parameter has no real id are listed as skipped. */
export async function forEachScreen(session, screens, params, visit) {
  const skipped = [];
  for (const screen of screens) {
    const path = resolvePath(screen, params);
    if (!path) { skipped.push(screen); continue; }
    const state = await openPath(session, path);
    await visit(screen, path, state);
  }
  return skipped;
}
