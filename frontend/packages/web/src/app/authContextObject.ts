import { createContext } from 'react';

/**
 * The context behind `AuthProvider`, in a module of its own: a shared helper that only asks whether there is a session
 * reads it without pulling in (or being replaced together with) the provider.
 */
export const authContextObject = createContext<unknown>(null);
