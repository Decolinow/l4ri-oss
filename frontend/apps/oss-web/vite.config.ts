import { defineConfig, type Plugin } from 'vite';
import react from '@vitejs/plugin-react';

/**
 * The bundle stylesheet is render-blocking by default, so on a slow network the first paint (the splash in index.html)
 * waited for 90 kB of CSS the splash does not use. Load it without blocking: the splash covers the page until the app
 * has mounted, and the script bundle is far larger than the stylesheet, so the styles are in place before React renders.
 */
function nonBlockingStyles(): Plugin {
  return {
    name: 'lari-non-blocking-styles',
    apply: 'build',
    transformIndexHtml: {
      order: 'post',
      handler: (html) => html.replace(
        /<link rel="stylesheet"([^>]*?) href="([^"]+)"([^>]*)>/g,
        (_match, before: string, href: string, after: string) =>
          `<link rel="stylesheet"${before} href="${href}"${after} media="print" onload="this.media='all'"><noscript><link rel="stylesheet" href="${href}"></noscript>`,
      ),
    },
  };
}

export default defineConfig({
  plugins: [react(), nonBlockingStyles()],
  resolve: {
    dedupe: ['react', 'react-dom', 'antd'],
  },
  server: {
    host: '0.0.0.0',
    port: 3000,
    // The shared shell is a sibling package; its dependencies (for example the Inter font files)
    // live in its own node_modules, which the dev server must be allowed to serve.
    fs: { allow: ['../..'] },
  },
  preview: {
    host: '0.0.0.0',
    port: 3000,
  },
});
