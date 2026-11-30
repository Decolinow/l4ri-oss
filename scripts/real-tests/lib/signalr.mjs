// A minimal SignalR (JSON protocol, WebSocket transport) client for the run hub, enough to subscribe to one run and
// collect its live events with their arrival times. Node 22 and later have a built-in WebSocket. Like the web client it connects with
// WebSockets only and no negotiate request (a connection token is valid only on the replica that issued it). Polling the
// events route is the fallback when this cannot connect; the report says which path ran.
const RS = '\u001e';

/**
 * Subscribes to a run over SignalR and resolves when a terminal event arrives (or on timeout).
 * Returns { ok, events: [{ event, receivedAt }], error }.
 */
export async function streamRun(client, runId, { timeoutMs = 120_000, terminal = ['RunCompleted', 'RunFailed', 'RunCancelled', 'BudgetExceeded', 'ContextLimitExceeded'] } = {}) {
  const events = [];
  try {
    const token = await client.login();
    if (typeof WebSocket !== 'function') return { ok: false, events, error: 'this Node has no built-in WebSocket' };
    const wsBase = client.url.replace(/^http/, 'ws');
    const socket = new WebSocket(`${wsBase}/hubs/lari/runs?access_token=${encodeURIComponent(token)}`);
    return await new Promise((resolve) => {
      let settled = false;
      const finish = (result) => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        try { socket.close(); } catch { /* already closed */ }
        resolve({ events, ...result });
      };
      const timer = setTimeout(() => finish({ ok: false, error: 'timed out waiting for the terminal event' }), timeoutMs);
      socket.addEventListener('open', () => socket.send(JSON.stringify({ protocol: 'json', version: 1 }) + RS));
      socket.addEventListener('error', () => finish({ ok: false, error: 'the WebSocket reported an error' }));
      socket.addEventListener('close', () => finish({ ok: events.some((entry) => terminal.includes(entry.event.type)), error: events.length ? undefined : 'closed before any event' }));
      socket.addEventListener('message', (message) => {
        for (const part of String(message.data).split(RS).filter(Boolean)) {
          let frame;
          try { frame = JSON.parse(part); } catch { continue; }
          if (frame.error && frame.type === undefined) return finish({ ok: false, error: `handshake error: ${frame.error}` });
          if (frame.type === undefined) {
            // The handshake answer ({}): subscribe to the run, replaying from the start.
            socket.send(JSON.stringify({ type: 1, invocationId: '1', target: 'SubscribeRun', arguments: [runId, 0] }) + RS);
          } else if (frame.type === 1 && frame.target === 'OnEvent') {
            const event = frame.arguments?.[0];
            if (event) events.push({ event, receivedAt: Date.now() });
            if (event && terminal.includes(event.type)) finish({ ok: true });
          } else if (frame.type === 3 && frame.error) {
            finish({ ok: false, error: `SubscribeRun failed: ${frame.error}` });
          } else if (frame.type === 7) {
            finish({ ok: false, error: 'the server closed the connection' });
          }
        }
      });
    });
  } catch (error) {
    return { ok: false, events, error: String(error?.message ?? error) };
  }
}
