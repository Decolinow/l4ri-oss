import { useAuth } from '../app/AuthContext';

/** Raw authenticated fetch for operations that need a Response body instead of parsed JSON. */
export function useAuthenticatedFetch() {
  return useAuth().apiFetch;
}
