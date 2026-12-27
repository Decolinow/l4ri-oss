import React, { useEffect, useRef } from 'react';

const SCRIPT_URL = 'https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit';

interface Turnstile {
  render: (container: HTMLElement, options: Record<string, unknown>) => string;
  remove: (widgetId: string) => void;
}

const turnstile = () => (window as unknown as { turnstile?: Turnstile }).turnstile;

/**
 * The Cloudflare Turnstile widget. Its script is loaded only when the server asks for the challenge, which it does only when
 * the host configured the keys. Remount it (change its key) to get a new answer: each one is accepted once.
 */
export function TurnstileChallenge({ siteKey, onToken }: { siteKey: string; onToken: (token: string | null) => void }) {
  const container = useRef<HTMLDivElement>(null);
  const report = useRef(onToken);
  report.current = onToken;

  useEffect(() => {
    let widget: string | undefined;
    let script = document.querySelector<HTMLScriptElement>(`script[src="${SCRIPT_URL}"]`);
    const render = () => {
      const api = turnstile();
      if (!api || !container.current || widget !== undefined) return;
      widget = api.render(container.current, {
        sitekey: siteKey,
        size: 'flexible',
        callback: (token: string) => report.current(token),
        'expired-callback': () => report.current(null),
        'error-callback': () => report.current(null),
      });
    };

    if (turnstile()) {
      render();
    } else {
      if (!script) {
        script = document.createElement('script');
        script.src = SCRIPT_URL;
        script.async = true;
        document.head.appendChild(script);
      }
      script.addEventListener('load', render);
    }

    return () => {
      script?.removeEventListener('load', render);
      if (widget !== undefined) turnstile()?.remove(widget);
      report.current(null);
    };
  }, [siteKey]);

  return <div ref={container} data-testid="human-challenge" />;
}
