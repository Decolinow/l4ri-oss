import React, { useEffect, useState } from 'react';
import { ensureLanguage, isLanguageReady, type LariLanguage } from '../i18n';

/**
 * Holds the application until the texts of the user's language are downloaded, so no screen is ever drawn in English first.
 * Nothing is drawn meanwhile (the host's splash stays). On a language change the screens stay as they are until the new
 * texts arrive; `children` receives the language to key them on, which changes only then.
 */
export function LanguageGate({ language, children }: { language: LariLanguage; children: (shownLanguage: LariLanguage) => React.ReactNode }) {
  const [shown, setShown] = useState<LariLanguage | null>(() => (isLanguageReady(language) ? language : null));

  useEffect(() => {
    let cancelled = false;
    void ensureLanguage(language).then(() => { if (!cancelled) setShown(language); });
    return () => { cancelled = true; };
  }, [language]);

  return shown ? <>{children(shown)}</> : null;
}
