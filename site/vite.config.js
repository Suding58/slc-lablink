import { readFileSync } from 'node:fs';
import { open } from 'node:fs/promises';
import { resolve } from 'node:path';
import { pipeline } from 'node:stream';
import tailwindcss from '@tailwindcss/vite';
import { defineConfig } from 'vite';

function localInstaller() {
  const { version } = JSON.parse(readFileSync(new URL('./package.json', import.meta.url), 'utf8'));
  const name = `SLC LabLink Setup ${version}.exe`;
  const file = resolve(import.meta.dirname, '.local-downloads', name);
  return {
    name: 'slc-local-installer',
    configureServer(server) {
      server.middlewares.use(async (request, response, next) => {
        if (request.url !== `/downloads/slc-lablink-setup-${version}.exe`) return next();
        if (request.method !== 'GET' && request.method !== 'HEAD') {
          response.writeHead(405, { Allow: 'GET, HEAD' }).end();
          return;
        }
        const handle = await open(file, 'r').catch(() => null);
        if (!handle) {
          response.writeHead(404).end();
          return;
        }
        try {
          const info = await handle.stat();
          if (!info.isFile()) {
            await handle.close();
            response.writeHead(404).end();
            return;
          }
          response.writeHead(200, {
            'Content-Type': 'application/octet-stream',
            'Content-Disposition': `attachment; filename="${name}"`,
            'Content-Length': info.size,
            'Cache-Control': 'no-store',
            'X-Content-Type-Options': 'nosniff',
          });
          if (request.method === 'HEAD') {
            await handle.close();
            response.end();
          } else {
            pipeline(handle.createReadStream(), response, () => {});
          }
        } catch (error) {
          await handle.close().catch(() => {});
          if (response.headersSent) response.destroy(error);
          else response.writeHead(500).end();
        }
      });
    },
  };
}

export default defineConfig({
  appType: 'mpa',
  plugins: [tailwindcss(), localInstaller()],
  build: {
    rolldownOptions: {
      input: [
        resolve(import.meta.dirname, 'index.html'),
        resolve(import.meta.dirname, 'guide/index.html'),
      ],
    },
  },
});
