// After a build: every internal link and #anchor exists, both languages have the same pages,
// each page has its policy, and nothing personal slipped in.
import { readdir, readFile } from 'node:fs/promises';
import { existsSync } from 'node:fs';
import { join } from 'node:path';

const BASE = '/midi-charts-autoeditor/';
const errors = [];
const files = (await readdir('dist', { recursive: true })).map((f) => f.replaceAll('\\', '/'));
const pages = new Map();
for (const f of files.filter((f) => f.endsWith('.html'))) pages.set(f, await readFile(join('dist', f), 'utf8'));

const ids = (html) => new Set([...html.matchAll(/\sid="([^"]+)"/g)].map((m) => m[1]));
for (const [f, html] of pages) {
  if (!html.includes('http-equiv="Content-Security-Policy"')) errors.push(`${f}: no policy`);
  const here = new URL(BASE + f.replace(/index\.html$/, ''), 'https://x.test');
  for (const [, raw] of html.matchAll(/<(?:a|link|img|script)\b[^>]*?\s(?:href|src)="([^"]+)"/g)) {
    const u = new URL(raw.replaceAll('&amp;', '&'), here);
    if (u.host !== 'x.test' || !u.protocol.startsWith('http')) continue;
    if (!u.pathname.startsWith(BASE)) { errors.push(`${f}: outside base ${raw}`); continue; }
    let t = decodeURIComponent(u.pathname.slice(BASE.length));
    if (t === '' || t.endsWith('/')) t += 'index.html';
    if (!existsSync(join('dist', t))) errors.push(`${f}: broken ${raw}`);
    else if (u.hash && pages.has(t) && !ids(pages.get(t)).has(decodeURIComponent(u.hash.slice(1)))) errors.push(`${f}: no anchor ${raw}`);
  }
}
for (const f of pages.keys()) {
  if (f === '404.html') continue;
  const twin = f.startsWith('en/') ? f.slice(3) : `en/${f}`;
  if (!pages.has(twin)) errors.push(`${f}: no translation`);
}
// PRIVATE_WORDS (comma separated, never committed): real names, e-mail, Windows user…
const words = (process.env.PRIVATE_WORDS ?? '').split(',').map((w) => w.trim().toLowerCase()).filter(Boolean);
words.push('c:\\users\\', 'c:/users/');
for (const f of files.filter((f) => /\.(html|js|css|xml|json|txt|svg)$/.test(f))) {
  const text = (await readFile(join('dist', f), 'utf8')).toLowerCase();
  for (const w of words) if (text.includes(w)) errors.push(`${f}: contains a private word or path`);
}
if (errors.length) { console.error([...new Set(errors)].join('\n')); process.exit(1); }
console.log(`${pages.size} pages, links and translations fine`);
