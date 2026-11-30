// The fictional account that the screenshot gallery shows. Nothing in a picture may identify the person who took it, so the login,
// the display name and the e-mail address of the administrator come from here and not from the real account of the stack.
//   LARI_DEMO_LOGIN   (default ada)               the user name the scenes sign in as, and the one the first-access scene creates
//   LARI_DEMO_NAME    (default Ada Admin)         the display name that every page shows
//   LARI_DEMO_EMAIL   (default ada@example.test)  the address that every page shows (the reserved .test domain never resolves)
// On a live stack the real administrator still signs in (LARI_ADMIN_USER); lib.mjs replaces its login, display name and address in the
// text of every page by the values below before a picture is taken. This module has no dependency, so it can be tested on its own.

export const DEFAULT_DEMO_ACCOUNT = Object.freeze({ login: 'ada', displayName: 'Ada Admin', email: 'ada@example.test' });

/** What the password field shows in a picture: a fixed placeholder, never the real password, so its length is not revealed. */
export const SHOWN_PASSWORD = 'demo-password';

/** Reads the demo account from the environment; a variable that is unset or blank keeps its default, an invalid one throws. */
export function demoAccount(env = process.env) {
  const pick = (name, fallback) => { const value = (env[name] ?? '').trim(); return value === '' ? fallback : value; };
  const account = {
    login: pick('LARI_DEMO_LOGIN', DEFAULT_DEMO_ACCOUNT.login),
    displayName: pick('LARI_DEMO_NAME', DEFAULT_DEMO_ACCOUNT.displayName),
    email: pick('LARI_DEMO_EMAIL', DEFAULT_DEMO_ACCOUNT.email),
  };
  if (/\s/.test(account.login)) throw new Error('LARI_DEMO_LOGIN must not contain whitespace.');
  if (!/^[^@\s]+@[^@\s]+$/.test(account.email)) throw new Error('LARI_DEMO_EMAIL must look like an e-mail address.');
  return Object.freeze(account);
}

/** The letters of the avatar: the first letters of the first two words of the display name, upper case. */
export function initialsOf(displayName) {
  return displayName.trim().split(/\s+/).filter(Boolean).slice(0, 2).map((word) => Array.from(word)[0].toUpperCase()).join('') || '?';
}

/**
 * The [real, fictional] pairs that are replaced in the text of every page: the address, the display name and the login of the account
 * that signs in. Pairs whose real value already equals the fictional one are skipped, and the longest value goes first so that an
 * address is replaced before the login that it contains.
 */
export function buildProfileMasks(me, adminUser, demo) {
  const pairs = [];
  const add = (real, fictional) => { if (typeof real === 'string' && real !== '' && real !== fictional) pairs.push([real, fictional]); };
  add(me?.email, demo.email);
  add(me?.displayName, demo.displayName);
  add(adminUser, demo.login);
  // The users list prints the login as "@login". When the real login equals the real display name, the plain value maps to the display
  // name, so the "@" form (one character longer, so it is replaced first) keeps a login a login.
  if (typeof adminUser === 'string' && adminUser !== '' && adminUser === me?.displayName) add('@' + adminUser, '@' + demo.login);
  return pairs.sort((a, b) => b[0].length - a[0].length);
}
