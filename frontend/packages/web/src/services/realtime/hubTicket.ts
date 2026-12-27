/**
 * The value a hub connection sends as `access_token`. A browser cannot set headers on a WebSocket, so the value travels in the
 * URL: it is a single-use ticket asked for right before each connection and reconnection, never the session token itself.
 * A server without the ticket route (404, while an upgrade is rolling out) still gets the session token.
 */
export async function fetchHubTicket(baseUrl: string, accessToken: string): Promise<string> {
  const response = await fetch(`${baseUrl}/api/auth/hub-ticket`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${accessToken}` },
  });
  if (response.status === 404) return accessToken;
  if (!response.ok) throw new Error(`Hub ticket request failed (${response.status}).`);
  const { ticket } = await response.json() as { ticket: string };
  return ticket;
}
