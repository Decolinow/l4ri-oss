// The gating rule of lib/lari.libsonnet, in Node, for the tests and for `build.mjs --list-skipped`.
//
// A panel is generated when every entry of its `needs` is available: a product metric that exists or is derived, an external series whose
// scrape job is among the build sources, and (for "metric.label") a label that is not planned. This module is an oracle of the jsonnet
// rule, kept deliberately small; the golden test compares the jsonnet output with the committed files, and the Node tests compare the
// committed files with this oracle, so a change in one of the three shows up.
import { loadInventory } from './promql.mjs';

export function defaultSources(inventory = loadInventory()) {
  return [...inventory.doc.defaultSources];
}

/**
 * The sources an alert rule file is built with: the dashboard sources (which include the opt-in kubelet and kube-state-metrics, see metrics.json).
 * A rule on a series that the install does not scrape (an opt-in source that is off) never fires; building with --sources that leave a source out drops its rules.
 */
export function alertSources(inventory = loadInventory()) {
  return [...inventory.doc.defaultSources, ...(inventory.doc.alertSources ?? [])];
}

export function entryAvailable(entry, sources) {
  return entry.status === 'exists' || entry.status === 'derived' || (entry.status === 'external' && (entry.job === 'any' || sources.includes(entry.job)));
}

/** Returns null when a need is available, otherwise a sentence that says what it waits for. */
export function blockedBy(need, byName, sources) {
  const [name, label] = need.split('.');
  const entry = byName.get(name);
  if (!entry) throw new Error(`unknown need ${need}`);
  if (!entryAvailable(entry, sources)) {
    if (entry.status === 'external') return `${name} needs the ${entry.job} scrape source (not enabled in this build)`;
    return `${name} is ${entry.status} (${entry.spec})`;
  }
  if (label && entry.plannedLabels?.[label]) return `${name} has no ${label} label yet (${entry.plannedLabels[label].spec})`;
  return null;
}

export function panelBlockers(panel, byName, sources) {
  return (panel.needs ?? []).map((need) => blockedBy(need, byName, sources)).filter(Boolean);
}

/** The ids of the panels a build with these sources generates, and the skipped ones with their reasons. */
export function expectedPanels(spec, { inventory = loadInventory(), sources = defaultSources(inventory), includePlanned = false } = {}) {
  const generated = [];
  const skipped = [];
  for (const section of spec.sections) {
    for (const panel of section.panels) {
      const blockers = includePlanned ? [] : panelBlockers(panel, inventory.byName, sources);
      if (blockers.length === 0) generated.push(panel);
      else skipped.push({ id: panel.id, title: panel.title, blockers });
    }
  }
  return { generated, skipped };
}
