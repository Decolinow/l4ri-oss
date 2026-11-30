import React, { useCallback, useMemo, useState } from 'react';
import { Button, Segmented, Select } from 'antd';
import { GraphExplorer, LariEmptyState } from '@lari/web/ui';
import type { GraphEdge, GraphKindDefinitions, GraphModel, GraphNode } from '@lari/web/ui';

/** Synthetic graphs for the graph explorer: fake names only, generated from a fixed seed so every visit shows the same picture. */

function random(seed: number) {
  let state = seed;
  return () => {
    state = (state * 1664525 + 1013904223) % 4294967296;
    return state / 4294967296;
  };
}

const FIRST = ['Ana', 'Bruno', 'Carla', 'Diego', 'Elisa', 'Felipe', 'Gabriela', 'Hugo', 'Irene', 'Jonas', 'Karen', 'Lucas', 'Marta', 'Nuno', 'Olivia', 'Paulo'];
const LAST = ['Almeida', 'Barros', 'Cardoso', 'Duarte', 'Esteves', 'Ferraz', 'Gomes', 'Honda', 'Ibrahim', 'Jardim', 'Klein', 'Lopes', 'Moura', 'Nunes'];
const ORGS = ['Northwind', 'Contoso', 'Fabrikam', 'Tailspin', 'Litware', 'Proseware', 'Adatum', 'Wingtip'];
const TECH = ['Qdrant', 'Neo4j', 'Redis', 'MongoDB', 'Kubernetes', 'Prometheus', 'Loki', 'PostgreSQL', 'OpenTelemetry', 'gRPC'];
const PLACES = ['São Paulo', 'Lisboa', 'Curitiba', 'Porto Alegre', 'Berlin', 'Austin', 'Recife', 'Montréal'];
const CONCEPTS = ['Hybrid search', 'Chunking', 'Embedding drift', 'Rate limiting', 'Backpressure', 'Idempotency', 'Reranking', 'Entity extraction', 'Retention policy', 'Consent'];

const RELATIONS: { kind: string; label: string }[] = [
  { kind: 'works_at', label: 'works at' },
  { kind: 'uses', label: 'uses' },
  { kind: 'located_in', label: 'is located in' },
  { kind: 'related_to', label: 'is related to' },
];

export function mediumGraph(count: number, seed = 7): GraphModel {
  const next = random(seed);
  const pick = <T,>(list: T[]) => list[Math.floor(next() * list.length)];
  const nodes: GraphNode[] = [];
  const kinds = ['Person', 'Organization', 'Technology', 'Place', 'Concept'];
  for (let index = 0; index < count; index += 1) {
    const kind = kinds[index % kinds.length];
    const label = kind === 'Person' ? `${pick(FIRST)} ${pick(LAST)}` : kind === 'Organization' ? `${pick(ORGS)} ${index}` : kind === 'Technology' ? `${pick(TECH)} ${index}` : kind === 'Place' ? `${pick(PLACES)} ${index}` : `${pick(CONCEPTS)} ${index}`;
    nodes.push({ id: `n${index}`, label, kind, weight: 1 + Math.floor(next() * next() * 60) });
  }
  const edges: GraphEdge[] = [];
  for (let index = 1; index < count; index += 1) {
    const links = 1 + Math.floor(next() * 2.2);
    for (let link = 0; link < links; link += 1) {
      const target = Math.floor(next() * next() * index);
      const relation = pick(RELATIONS);
      edges.push({ id: `e${index}-${target}-${link}`, source: `n${index}`, target: `n${target}`, kind: relation.kind, label: relation.label, weight: 1 + Math.floor(next() * 8) });
    }
  }
  return { nodes, edges };
}

export function smallGraph(): GraphModel {
  return {
    nodes: [
      { id: 'doc', label: 'Returns policy', kind: 'Document', weight: 12 },
      { id: 'a', label: 'Returns window', kind: 'Concept', weight: 6 },
      { id: 'b', label: 'Refund', kind: 'Concept', weight: 5 },
      { id: 'c', label: 'Customer', kind: 'Person', weight: 3 },
      { id: 'd', label: 'Warehouse', kind: 'Place', weight: 2 },
      { id: 'e', label: 'Carrier', kind: 'Organization', weight: 2 },
      { id: 'f', label: 'Store credit', kind: 'Concept', weight: 1 },
      { id: 'g', label: 'Support desk', kind: 'Organization', weight: 4 },
    ],
    edges: [
      { id: '1', source: 'doc', target: 'a', kind: 'mentions', label: 'mentions', weight: 6 },
      { id: '2', source: 'doc', target: 'b', kind: 'mentions', label: 'mentions', weight: 5 },
      { id: '3', source: 'doc', target: 'c', kind: 'mentions', label: 'mentions', weight: 3 },
      { id: '4', source: 'doc', target: 'd', kind: 'mentions', label: 'mentions', weight: 2 },
      { id: '5', source: 'a', target: 'b', kind: 'related_to', label: 'triggers', weight: 3 },
      { id: '6', source: 'b', target: 'f', kind: 'related_to', label: 'can become', weight: 1 },
      { id: '7', source: 'e', target: 'd', kind: 'located_in', label: 'delivers to', weight: 2 },
      { id: '8', source: 'g', target: 'c', kind: 'related_to', label: 'helps', weight: 2 },
      { id: '9', source: 'c', target: 'g', kind: 'related_to', label: 'contacts', weight: 2 },
      { id: '10', source: 'doc', target: 'g', kind: 'mentions', label: 'mentions', weight: 4 },
      { id: '11', source: 'doc', target: 'e', kind: 'mentions', label: 'mentions', weight: 2 },
      { id: '12', source: 'doc', target: 'f', kind: 'mentions', label: 'mentions', weight: 1 },
    ],
  };
}

export function longLabelGraph(locale: 'pt-BR' | 'en'): GraphModel {
  const pt = locale === 'pt-BR';
  const names = pt
    ? ['Política de devolução e troca de mercadorias adquiridas em loja física ou online', 'Responsável pela conciliação financeira das operações internacionais', 'Associação Brasileira de Normas Técnicas e Regulamentação', 'Ação extraordinária de proteção de dados pessoais', 'São José dos Pinhais', 'Coordenação-Geral de Tecnologia da Informação']
    : ['Policy for returning and exchanging goods bought in a store or online', 'Owner of the reconciliation of international financial operations', 'International Association of Standards and Technical Regulation', 'Extraordinary data protection review of personal records', 'Saint Petersburg', 'Office of the Chief Information Technology Coordinator'];
  const kinds = ['Document', 'Person', 'Organization', 'Concept', 'Place', 'Organization'];
  return {
    nodes: names.map((label, index) => ({ id: `l${index}`, label, kind: kinds[index], weight: 10 - index })),
    edges: [
      { id: 'l-1', source: 'l0', target: 'l1', kind: 'related_to', label: pt ? 'é de responsabilidade de' : 'is the responsibility of' },
      { id: 'l-2', source: 'l1', target: 'l2', kind: 'works_at', label: pt ? 'atua na' : 'works at' },
      { id: 'l-3', source: 'l0', target: 'l3', kind: 'related_to', label: pt ? 'trata de' : 'covers' },
      { id: 'l-4', source: 'l2', target: 'l4', kind: 'located_in', label: pt ? 'fica em' : 'is located in' },
      { id: 'l-5', source: 'l5', target: 'l2', kind: 'works_at', label: pt ? 'integra a' : 'is part of' },
      { id: 'l-6', source: 'l3', target: 'l5', kind: 'related_to', label: pt ? 'é revisada por' : 'is reviewed by' },
    ],
  };
}

interface MemoryNodeMeta { owner: string; quote?: string; confidence: number }

/** A memory-shaped model, to show the reuse: owners and confidence as host filters, the evidence quote as a detail section. */
function memoryGraph(): GraphModel<MemoryNodeMeta> {
  const next = random(11);
  const owners = ['user-a', 'user-b', 'user-c'];
  const types = ['Preference', 'Fact', 'Decision', 'Person', 'Project'];
  const nodes: GraphNode<MemoryNodeMeta>[] = Array.from({ length: 36 }, (_, index) => ({
    id: `m${index}`,
    label: `${types[index % types.length]} ${index + 1}: ${['prefers short answers', 'works on the billing export', 'decided to use weekly reports', 'is the contact for onboarding', 'asked to keep dates in ISO format'][index % 5]}`,
    kind: types[index % types.length],
    weight: Math.round(next() * 100) / 100,
    meta: { owner: owners[index % owners.length], confidence: Math.round(next() * 100) / 100, quote: index % 2 === 0 ? 'From the conversation: "Please keep the weekly report to one page and send it on Mondays."' : undefined },
  }));
  const edges: GraphEdge[] = nodes.slice(1).map((node, index) => ({ id: `me${index}`, source: node.id, target: `m${Math.floor(next() * (index + 1))}`, kind: index % 4 === 0 ? 'contradicts' : 'supports', label: index % 4 === 0 ? 'contradicts' : 'supports' }));
  return { nodes, edges };
}

type CaseId = 'small' | 'medium' | 'large' | 'one' | 'empty' | 'long-pt' | 'long-en' | 'loading' | 'memory';

const CASES: { value: CaseId; label: string }[] = [
  { value: 'small', label: 'Small (8)' },
  { value: 'medium', label: 'Medium (150)' },
  { value: 'large', label: 'Large (1500)' },
  { value: 'one', label: 'One node' },
  { value: 'empty', label: 'Empty' },
  { value: 'long-pt', label: 'Long labels pt-BR' },
  { value: 'long-en', label: 'Long labels en' },
  { value: 'loading', label: 'Loading' },
  { value: 'memory', label: 'Memory-like' },
];

const KINDS: GraphKindDefinitions = { Document: { slot: 7, shape: 'square' } };

function MemoryExample() {
  const model = useMemo(() => memoryGraph(), []);
  const [owner, setOwner] = useState('all');
  const [minConfidence, setMinConfidence] = useState(0);
  const [mode, setMode] = useState<'map' | 'relations'>('map');
  const nodePredicate = useCallback((node: GraphNode<MemoryNodeMeta>) => (owner === 'all' || node.meta?.owner === owner) && (node.meta?.confidence ?? 0) >= minConfidence, [owner, minConfidence]);
  return (
    <GraphExplorer<MemoryNodeMeta>
      model={model}
      nodePredicate={nodePredicate}
      extraFilterCount={(owner === 'all' ? 0 : 1) + (minConfidence > 0 ? 1 : 0)}
      onResetExtraFilters={() => { setOwner('all'); setMinConfidence(0); }}
      toolbarLeading={<Segmented value={mode} onChange={setMode} options={[{ value: 'map', label: 'Memory map' }, { value: 'relations', label: 'Entities and relations' }]} aria-label="Mode" />}
      filterExtra={(
        <div className="gallery-graph-extra">
          <Select value={owner} onChange={setOwner} aria-label="User" options={[{ value: 'all', label: 'All users' }, ...['user-a', 'user-b', 'user-c'].map((value) => ({ value, label: value }))]} />
          <Select value={minConfidence} onChange={setMinConfidence} aria-label="Confidence" options={[0, 0.5, 0.8].map((value) => ({ value, label: value === 0 ? 'Any confidence' : `Confidence from ${value}` }))} />
        </div>
      )}
      renderNodeDetail={({ node }) => ({
        subtitle: `Owner ${node.meta?.owner}`,
        properties: [{ label: 'Confidence', value: String(node.meta?.confidence) }],
        sections: node.meta?.quote ? [{ key: 'evidence', title: 'Evidence', content: <blockquote className="lari-graph-detail__quote">{node.meta.quote}</blockquote> }] : [],
        actions: <Button size="small">Open memory</Button>,
      })}
    />
  );
}

/** The graph explorer on synthetic data, one case at a time (also `?case=large` in the address, for the review captures). */
export function GraphExplorerGallery() {
  const initial = (new URLSearchParams(window.location.search).get('case') as CaseId | null) ?? 'small';
  const [selected, setSelected] = useState<CaseId>(CASES.some((entry) => entry.value === initial) ? initial : 'small');
  const model = useMemo<GraphModel>(() => {
    switch (selected) {
      case 'medium': return mediumGraph(150);
      case 'large': return mediumGraph(1500, 3);
      case 'one': return { nodes: [{ id: 'solo', label: 'A single entity', kind: 'Concept', weight: 3 }], edges: [] };
      case 'empty': return { nodes: [], edges: [] };
      case 'long-pt': return longLabelGraph('pt-BR');
      case 'long-en': return longLabelGraph('en');
      default: return smallGraph();
    }
  }, [selected]);

  return (
    <div className="gallery-graph" data-case={selected}>
      <Segmented value={selected} onChange={(value) => setSelected(value as CaseId)} options={CASES} />
      <div className="gallery-graph__stage">
        {selected === 'memory' ? <MemoryExample /> : (
          <GraphExplorer
            key={selected}
            model={model}
            kinds={KINDS}
            loading={selected === 'loading'}
            emptyState={<LariEmptyState title="The graph is empty" description="Index documents with entity extraction to fill it." />}
            ariaLabel="Synthetic graph"
            renderNodeDetail={({ node }) => ({
              sections: [{ key: 'about', title: 'About', content: <p>{`Made-up data for ${node.label}.`}</p> }],
              actions: <Button size="small" type="primary">Open in explorer</Button>,
            })}
          />
        )}
      </div>
    </div>
  );
}
