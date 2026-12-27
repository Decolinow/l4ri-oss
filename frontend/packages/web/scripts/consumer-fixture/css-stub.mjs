// The package's components import their style sheets, as a bundler expects. Plain Node cannot load them, so the
// runtime smoke treats every style sheet as an empty module.
import { register } from 'node:module';

register(`data:text/javascript,export async function load(url, context, next) {
  return url.endsWith('.css') ? { format: 'module', source: '', shortCircuit: true } : next(url, context);
}`);
