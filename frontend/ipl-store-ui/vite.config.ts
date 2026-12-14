import { defineConfig } from 'vitest/config';
import react from '@vitejs/plugin-react';

// Same-origin in every environment: Vite proxies /api in dev, nginx proxies it in Docker/Azure.
// That removes CORS from the production path and keeps the API off the public internet.
export default defineConfig({
  plugins: [react()],
  server: {
    port: 5173,
    proxy: { '/api': { target: process.env.API_PROXY_TARGET ?? 'http://localhost:5080', changeOrigin: true } },
  },
  test: { environment: 'jsdom', setupFiles: './src/testSetup.ts' },
});
