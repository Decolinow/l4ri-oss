import { readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';

/** A stylesheet with its relative `@import` lines replaced by the imported text, which is what the bundler ships. */
export const readStylesheet = (file) => readFileSync(file, 'utf8')
  .replace(/^@import '(\.[^']+)';\r?\n/gm, (_, part) => readStylesheet(resolve(dirname(file), part)));

/** The shared stylesheets in the order the application imports them; `folder` is `src` or `dist`, under the package root. */
export const readAppStyles = (folder = 'src') => ['App.css', 'chat.css']
  .map((file) => readStylesheet(join(process.cwd(), folder, 'app', file)))
  .join('\n');
