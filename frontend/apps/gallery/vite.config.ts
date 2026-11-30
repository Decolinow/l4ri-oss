import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { defineConfig, type Plugin } from 'vite';
import react from '@vitejs/plugin-react';

const here = path.dirname(fileURLToPath(import.meta.url));
const toPosix = (value: string) => value.split(path.sep).join('/');
const webDist = toPosix(path.resolve(here, '../../packages/web/dist'));
const mockAuth = toPosix(path.resolve(here, 'src/mockAuth.tsx'));

// The package build is the single source of the design system: public pieces come from `@lari/web/ui`, and the few
// pieces that are not exported (theme provider, tokens, application chrome) are read from the same build output by path
// (`@lari-internal`), so every module is loaded exactly once. Only the authentication context is replaced.
const mockAuthContext: Plugin = {
  name: 'gallery-mock-auth-context',
  enforce: 'pre',
  resolveId(id, importer) {
    if (importer && /\/AuthContext(\.js)?$/.test(id) && toPosix(importer).startsWith(`${webDist}/`)) return mockAuth;
    return null;
  },
};

export default defineConfig({
  plugins: [mockAuthContext, react()],
  // The package reads process.env.REACT_APP_API_URL when no runtime config exists; the chat sections import it.
  define: { 'process.env.REACT_APP_API_URL': '""' },
  resolve: {
    alias: { '@lari-internal': webDist },
    dedupe: ['react', 'react-dom', 'antd', '@ant-design/icons', 'dayjs'],
  },
  server: { host: '127.0.0.1', port: 3103 },
  preview: { host: '127.0.0.1', port: 3103 },
});
