declare module '*.css';

declare module '*.svg' {
  const assetUrl: string;
  export default assetUrl;
}

interface Window {
  __LARI_CONFIG__?: {
    apiUrl?: string;
  };
}
