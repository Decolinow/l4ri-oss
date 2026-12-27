import { useLayoutEffect } from 'react';
import { useUserPreferences } from './userPreferences';

/**
 * Publishes the preferences that are pure CSS (motion and message text size) as attributes of the root element, so a
 * change applies at once without re-rendering the tree. It restores what it touched on unmount.
 */
export function PreferenceEffects() {
  const [preferences] = useUserPreferences();

  useLayoutEffect(() => {
    document.documentElement.lang = preferences.language;
  }, [preferences.language]);

  useLayoutEffect(() => {
    const root = document.documentElement;
    const previous = {
      motion: root.getAttribute('data-lari-motion'),
      size: root.getAttribute('data-lari-message-size'),
    };
    // `reduce` forces reduced motion; `allow` keeps motion even when the operating system asks to reduce it; absent follows the system.
    if (preferences.motion === 'on') root.setAttribute('data-lari-motion', 'reduce');
    else if (preferences.motion === 'off') root.setAttribute('data-lari-motion', 'allow');
    else root.removeAttribute('data-lari-motion');
    if (preferences.messageTextSize === 'default') root.removeAttribute('data-lari-message-size');
    else root.setAttribute('data-lari-message-size', preferences.messageTextSize);
    return () => {
      if (previous.motion === null) root.removeAttribute('data-lari-motion');
      else root.setAttribute('data-lari-motion', previous.motion);
      if (previous.size === null) root.removeAttribute('data-lari-message-size');
      else root.setAttribute('data-lari-message-size', previous.size);
    };
  }, [preferences.motion, preferences.messageTextSize]);

  return null;
}
