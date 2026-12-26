// Adds a Content-Security-Policy to every built page. GitHub Pages cannot send custom headers,
// so it travels as a <meta>; inline scripts are allowed one by one, by hash.
import { createHash } from 'node:crypto';
import { readdir, readFile, writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';

const INLINE = /<script(?![^>]*\ssrc=)([^>]*)>([\s\S]*?)<\/script>/g;

export function policy(html) {
  const hashes = new Set();
  for (const [, attrs, body] of html.matchAll(INLINE)) {
    if (/type="(application\/(ld\+)?json|speculationrules)"/.test(attrs) || !body) continue;
    hashes.add(`'sha256-${createHash('sha256').update(body.replace(/\r\n?/g, '\n')).digest('base64')}'`);
  }
  return [
    "default-src 'none'",
    ["script-src 'self' 'wasm-unsafe-eval'", ...hashes].join(' '),
    "style-src 'self' 'unsafe-inline'",
    "img-src 'self' data:",
    "media-src 'self'",
    "font-src 'self' data:",
    "connect-src 'self'",
    "worker-src 'self'",
    "manifest-src 'self'",
    "base-uri 'none'",
    "form-action 'none'",
  ].join('; ');
}

export default function csp() {
  return {
    name: 'csp-meta',
    hooks: {
      'astro:build:done': async ({ dir, logger }) => {
        const root = fileURLToPath(dir);
        let n = 0;
        for (const f of await readdir(root, { recursive: true })) {
          if (!f.endsWith('.html')) continue;
          const path = join(root, f);
          const html = await readFile(path, 'utf8');
          const tag = `<meta http-equiv="Content-Security-Policy" content="${policy(html)}"><meta name="referrer" content="strict-origin-when-cross-origin">`;
          const out = html.replace(/<meta charset="utf-8"\s*\/?>/i, (m) => m + tag);
          if (out === html) throw new Error(`csp: no <meta charset> in ${f}`);
          await writeFile(path, out);
          n++;
        }
        logger.info(`${n} pages`);
      },
    },
  };
}
