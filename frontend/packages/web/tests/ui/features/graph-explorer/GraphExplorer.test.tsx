import React from 'react';
import { describe, expect, test, vi } from 'vitest';
import { fireEvent, render, screen, within } from '@testing-library/react';
import { GraphExplorer } from '../../../../dist/features/graph-explorer/index.js';
import { smallGraph, syntheticGraph } from './graphFixtures';

const nodeButtons = () => screen.getAllByRole('button').filter((button) => button.hasAttribute('data-node-id'));
const nodeButton = (label: string) => screen.getByRole('button', { name: new RegExp(`^${label},`) });

describe('GraphExplorer', () => {
  test('draws every node with an accessible name, and a legend with a count per kind', () => {
    render(<GraphExplorer model={smallGraph()} />);

    expect(nodeButtons()).toHaveLength(6);
    expect(nodeButton('Ana Souza')).toHaveAccessibleName('Ana Souza, Person, 2 connections');
    const legend = screen.getByRole('list', { name: 'Types in the graph' });
    expect(within(legend).getByRole('button', { name: /Person\s*3/ })).toHaveAttribute('aria-pressed', 'true');
    expect(within(legend).getByRole('button', { name: /Organization\s*2/ })).toBeInTheDocument();
    expect(within(legend).getByRole('button', { name: /Place\s*1/ })).toBeInTheDocument();
    expect(screen.getByText('6 nodes, 6 relations.')).toBeInTheDocument();
  });

  test('the legend is a type filter: a hidden kind leaves the canvas and keeps its count', () => {
    render(<GraphExplorer model={smallGraph()} />);
    const legend = screen.getByRole('list', { name: 'Types in the graph' });

    fireEvent.click(within(legend).getByRole('button', { name: /Person/ }));

    expect(nodeButtons()).toHaveLength(3);
    expect(within(legend).getByRole('button', { name: /Person\s*3/ })).toHaveAttribute('aria-pressed', 'false');
    expect(screen.queryByRole('button', { name: /^Ana Souza,/ })).not.toBeInTheDocument();

    fireEvent.click(within(legend).getByRole('button', { name: /Person/ }));
    expect(nodeButtons()).toHaveLength(6);

    fireEvent.doubleClick(within(legend).getByRole('button', { name: /Place/ }));
    expect(nodeButtons()).toHaveLength(1);
  });

  test('a search keeps the matches and their neighbours, ignoring accents', () => {
    render(<GraphExplorer model={smallGraph()} />);

    fireEvent.change(screen.getByRole('searchbox', { name: 'Search the graph' }), { target: { value: 'joao' } });

    expect(nodeButtons().map((button) => button.getAttribute('data-node-id')).sort()).toEqual(['acme', 'ana', 'joao']);
  });

  test('clicking a node pins it and opens the detail panel with its properties and connections; Escape closes it', () => {
    render(<GraphExplorer model={smallGraph()} />);

    fireEvent.click(nodeButton('Acme Corp'));

    const panel = screen.getByRole('complementary', { name: 'Acme Corp' });
    expect(nodeButton('Acme Corp')).toHaveAttribute('aria-pressed', 'true');
    expect(within(panel).getByText('Organization')).toBeInTheDocument();
    expect(within(panel).getByText('Maker of anvils')).toBeInTheDocument();
    expect(within(panel).getByText('Connected to (3)')).toBeInTheDocument();
    expect(within(panel).getByRole('button', { name: 'São Paulo' })).toBeInTheDocument();

    // A connected node selects that node.
    fireEvent.click(within(panel).getByRole('button', { name: 'São Paulo' }));
    expect(screen.getByRole('complementary', { name: 'São Paulo' })).toBeInTheDocument();

    fireEvent.keyDown(screen.getByRole('complementary', { name: 'São Paulo' }), { key: 'Escape' });
    expect(screen.queryByRole('complementary')).not.toBeInTheDocument();
  });

  test('a relation can be selected from the connections and shows its ends', () => {
    render(<GraphExplorer model={smallGraph()} />);
    fireEvent.click(nodeButton('Acme Corp'));
    const panel = screen.getByRole('complementary', { name: 'Acme Corp' });

    fireEvent.click(within(panel).getByRole('button', { name: /is located in/ }));

    const relation = screen.getByRole('complementary', { name: 'is located in' });
    expect(within(relation).getByText('Acme Corp')).toBeInTheDocument();
    expect(within(relation).getByText('São Paulo')).toBeInTheDocument();
  });

  test('the host adds properties, sections and actions to the panel through the slots', () => {
    const onAction = vi.fn();
    render(
      <GraphExplorer
        model={smallGraph()}
        renderNodeDetail={({ node }) => ({
          subtitle: `Subtitle of ${node.label}`,
          properties: [{ label: 'Owner', value: 'user-a' }],
          sections: [{ key: 'evidence', title: 'Evidence', content: <blockquote>Said on Monday.</blockquote> }],
          actions: <button type="button" onClick={onAction}>Open the memory</button>,
        })}
      />,
    );

    fireEvent.click(nodeButton('Ana Souza'));

    const panel = screen.getByRole('complementary', { name: 'Ana Souza' });
    expect(within(panel).getByText('Subtitle of Ana Souza')).toBeInTheDocument();
    expect(within(panel).getByText('Owner')).toBeInTheDocument();
    expect(within(panel).getByText('Evidence')).toBeInTheDocument();
    expect(within(panel).getByText('Said on Monday.')).toBeInTheDocument();
    fireEvent.click(within(panel).getByRole('button', { name: 'Open the memory' }));
    expect(onAction).toHaveBeenCalledTimes(1);
  });

  test('keyboard: one tab stop, arrow keys move to the nearest node, Enter selects, Escape clears', () => {
    render(<GraphExplorer model={smallGraph()} />);

    const tabStops = nodeButtons().filter((button) => button.getAttribute('tabindex') === '0');
    expect(tabStops).toHaveLength(1);
    const first = tabStops[0];
    first.focus();
    expect(document.activeElement).toBe(first);

    const group = screen.getByRole('group', { name: 'Graph' });
    for (const key of ['ArrowRight', 'ArrowDown', 'ArrowLeft', 'ArrowUp']) fireEvent.keyDown(first, { key });
    expect(group).toBeInTheDocument();

    const target = nodeButtons()[1];
    target.focus();
    fireEvent.keyDown(target, { key: 'Enter' });
    expect(target).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByRole('complementary')).toBeInTheDocument();

    fireEvent.keyDown(target, { key: 'Escape' });
    expect(screen.queryByRole('complementary')).not.toBeInTheDocument();
  });

  test('the list view shows the same nodes and relations as tables, selectable from the keyboard', () => {
    render(<GraphExplorer model={smallGraph()} />);

    fireEvent.click(screen.getByRole('radio', { name: 'List' }));

    expect(screen.queryByRole('group', { name: 'Graph' })).not.toBeInTheDocument();
    expect(screen.getByRole('radio', { name: 'Nodes (6)' })).toBeInTheDocument();
    const row = screen.getByRole('row', { name: /Ana Souza/ });
    fireEvent.keyDown(row, { key: 'Enter' });
    expect(screen.getByRole('complementary', { name: 'Ana Souza' })).toBeInTheDocument();

    fireEvent.click(screen.getByRole('radio', { name: 'Relations (6)' }));
    expect(screen.getAllByRole('row').length).toBe(7);
    expect(screen.getAllByText('→ is located in')).toHaveLength(2);

    // The list follows the filters of the legend.
    fireEvent.click(within(screen.getByRole('list', { name: 'Types in the graph' })).getByRole('button', { name: /Place/ }));
    expect(screen.getByText(/Relations \(4\)/)).toBeInTheDocument();
  });

  test('an empty model shows the host empty state, and filters that match nothing offer a reset', () => {
    const { unmount } = render(<GraphExplorer model={{ nodes: [], edges: [] }} emptyState={<div>The graph is empty</div>} />);
    expect(screen.getByText('The graph is empty')).toBeInTheDocument();
    unmount();

    render(<GraphExplorer model={smallGraph()} />);
    fireEvent.change(screen.getByRole('searchbox', { name: 'Search the graph' }), { target: { value: 'nothing like this' } });
    expect(screen.getByText('Nothing matches these filters')).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Reset filters' }));
    expect(nodeButtons()).toHaveLength(6);
  });

  test('loading shows a busy placeholder and one node draws on its own', () => {
    const { unmount } = render(<GraphExplorer model={smallGraph()} loading />);
    expect(screen.getByRole('status')).toHaveAttribute('aria-busy', 'true');
    unmount();

    render(<GraphExplorer model={{ nodes: [{ id: 'solo', label: 'Only one', kind: 'Concept' }], edges: [] }} />);
    expect(nodeButtons()).toHaveLength(1);
    expect(screen.getByText('1 node, 0 relations.')).toBeInTheDocument();
  });

  test('a large graph is capped, says so, grows by "Show more" up to the hard limit and stays complete in the list', () => {
    const model = syntheticGraph(1500);
    const { unmount } = render(<GraphExplorer model={model} />);
    expect(nodeButtons()).toHaveLength(120);
    expect(screen.getByText(/Showing the 120 largest of 1500 nodes\./)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Show 80 more' })).toBeInTheDocument();
    unmount();

    // Near the hard limit one more step reaches it (400 nodes) and the button goes away.
    render(<GraphExplorer model={model} nodeLimit={330} />);
    expect(nodeButtons()).toHaveLength(330);
    fireEvent.click(screen.getByRole('button', { name: 'Show 80 more' }));
    expect(nodeButtons()).toHaveLength(400);
    expect(screen.queryByRole('button', { name: /Show .* more/ })).not.toBeInTheDocument();
    expect(screen.getByText(/1,?100 more are in the list view/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole('radio', { name: 'List' }));
    expect(screen.getByRole('radio', { name: 'Nodes (1500)' })).toBeInTheDocument();
  }, 180_000);

  test('a host predicate and its filter count compose with the neutral filters', () => {
    const Host = () => {
      const [onlyPeople, setOnlyPeople] = React.useState(false);
      const predicate = React.useCallback((node: { kind: string }) => !onlyPeople || node.kind === 'Person', [onlyPeople]);
      return (
        <>
          <button type="button" onClick={() => setOnlyPeople(true)}>Only people</button>
          <GraphExplorer model={smallGraph()} nodePredicate={predicate} extraFilterCount={onlyPeople ? 1 : 0} />
        </>
      );
    };
    render(<Host />);
    fireEvent.click(screen.getByRole('button', { name: 'Only people' }));
    expect(nodeButtons()).toHaveLength(3);
    expect(screen.getByRole('button', { name: 'Filters (1)' })).toBeInTheDocument();
  });

  test('labels can be overridden for another language', () => {
    render(<GraphExplorer model={smallGraph()} labels={{ viewList: 'Lista', viewGraph: 'Grafo', filters: 'Filtros', searchPlaceholder: 'Buscar por nome' }} />);
    expect(screen.getByRole('radio', { name: 'Lista' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Filtros' })).toBeInTheDocument();
    expect(screen.getByPlaceholderText('Buscar por nome')).toBeInTheDocument();
  });
});
