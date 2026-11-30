import { useCallback } from 'react';
import { useAuth } from '../app/AuthContext';

export type SignalRAccessTokenFactory = () => string | Promise<string>;

/** Gives a SignalR transport a current token without exposing storage or token state to its module. */
export function useSignalRAccessTokenFactory(): SignalRAccessTokenFactory | null {
  const { accessToken } = useAuth();
  const getAccessToken = useCallback(() => accessToken ?? '', [accessToken]);

  return accessToken ? getAccessToken : null;
}
