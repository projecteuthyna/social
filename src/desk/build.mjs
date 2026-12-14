// Builds the Social Desk's pages into the service's wwwroot/desk (or the
// folder given with --out): one page, one script, one stylesheet, and the
// design system's tokens and fonts beside them.
import { build } from 'esbuild';
import { cp, mkdir, rm } from 'node:fs/promises';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const given = process.argv.indexOf('--out');
const out = resolve(given > 0 ? process.argv[given + 1] : resolve(here, '../Social/wwwroot/desk'));
const system = resolve(here, '../../design-system');

await rm(out, { recursive: true, force: true });
await mkdir(resolve(out, 'assets'), { recursive: true });
await build({
  entryPoints: { desk: resolve(here, 'src/main.tsx'), 'desk-styles': resolve(here, 'src/styles.css') },
  outdir: resolve(out, 'assets'),
  bundle: true,
  minify: true,
  format: 'esm',
  target: 'es2022',
  jsx: 'automatic',
  jsxImportSource: 'preact',
  // An icon is its file's text, drawn inline so it takes the colour of the words beside it.
  loader: { '.svg': 'text' },
  legalComments: 'linked',
  logLevel: 'info',
});
await cp(resolve(system, 'tokens.css'), resolve(out, 'assets/tokens.css'));
await cp(resolve(system, 'fonts'), resolve(out, 'assets/fonts'), { recursive: true });
await cp(resolve(here, 'index.html'), resolve(out, 'index.html'));
