import type { GraphModel } from '../../../../dist/features/graph-explorer/index.js';

/** A tiny graph: three people, two organisations and a place, six relations of two kinds. */
export function smallGraph(): GraphModel {
  return {
    nodes: [
      { id: 'ana', label: 'Ana Souza', kind: 'Person', weight: 9 },
      { id: 'joao', label: 'João Pereira', kind: 'Person', weight: 4 },
      { id: 'bia', label: 'Bia', kind: 'Person', weight: 2 },
      { id: 'acme', label: 'Acme Corp', kind: 'Organization', weight: 7, description: 'Maker of anvils' },
      { id: 'beta', label: 'Beta Labs', kind: 'Organization', weight: 3 },
      { id: 'sp', label: 'São Paulo', kind: 'Place', weight: 5 },
    ],
    edges: [
      { id: 'e1', source: 'ana', target: 'acme', kind: 'works_at', label: 'works at', weight: 5 },
      { id: 'e2', source: 'joao', target: 'acme', kind: 'works_at', label: 'works at', weight: 2 },
      { id: 'e3', source: 'bia', target: 'beta', kind: 'works_at', label: 'works at', weight: 1 },
      { id: 'e4', source: 'acme', target: 'sp', kind: 'located_in', label: 'is located in', weight: 3 },
      { id: 'e5', source: 'beta', target: 'sp', kind: 'located_in', label: 'is located in', weight: 1 },
      { id: 'e6', source: 'ana', target: 'joao', kind: 'works_at', label: 'mentors', directed: true },
    ],
  };
}

/** A deterministic synthetic graph of `count` nodes over `kinds` kinds, each node linked to two earlier ones. */
export function syntheticGraph(count: number, kinds = 5): GraphModel {
  const nodes = Array.from({ length: count }, (_, index) => ({
    id: `n${index}`,
    label: `Node number ${index} with a fairly long descriptive name`,
    kind: `Kind ${index % kinds}`,
    weight: 1 + ((index * 7919) % 97),
  }));
  const edges = nodes.slice(1).flatMap((node, index) => {
    const own = index + 1;
    const links = [Math.floor(own / 2), Math.floor((own * 3) / 5)].filter((target, position, list) => target !== own && list.indexOf(target) === position);
    return links.map((target) => ({ id: `e${own}-${target}`, source: node.id, target: `n${target}`, kind: own % 3 === 0 ? 'mentions' : 'related', weight: 1 + (own % 5) }));
  });
  return { nodes, edges };
}
