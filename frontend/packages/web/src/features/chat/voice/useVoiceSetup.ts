import { useCallback, useEffect, useState } from 'react';
import { acceptVoiceConsent, loadVoiceSetup, type ApiFetch, type VoiceSetup } from './voiceClient';

export function useVoiceSetup(apiFetch: ApiFetch) {
  const [setup, setSetup] = useState<VoiceSetup | null>(null);

  useEffect(() => {
    let cancelled = false;
    void loadVoiceSetup(apiFetch).then((loaded) => {
      if (!cancelled) setSetup(loaded);
    });
    return () => { cancelled = true; };
  }, [apiFetch]);

  const accept = useCallback(async () => {
    if (!setup) return;
    await acceptVoiceConsent(apiFetch, setup.consentVersion);
    setSetup({ ...setup, consentAccepted: true });
  }, [apiFetch, setup]);

  return { setup, accept };
}
