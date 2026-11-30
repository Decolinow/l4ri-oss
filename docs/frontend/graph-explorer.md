# Graph explorer

The graph explorer is the shared, domain-neutral kit behind every node-and-link screen of the console. The Graph tab of the RAG screen uses it today in both modes (Documents: the document in the middle, the entities extracted from it around it; Entities: one entity and its neighbours); a screen of the memory graph is meant to reuse it by mapping its own data to the same model. The code is [`frontend/packages/web/src/features/graph-explorer`](../../frontend/packages/web/src/features/graph-explorer/index.ts) and it is exported from `@lari/web/ui`.

It knows nothing about documents, entities, memories or users. What a screen supplies is a model, a few names for its kinds and the content of the detail panel; everything else (layout, colours, filters, the list alternative, keyboard, the cap on large graphs) comes from the kit.

## What is on screen

- **A toolbar**: a search box, a Filters button with a badge that counts the active filters, a Graph and List switch, a layout switch (Connected, By type) and zoom out, zoom in and fit. On a phone the layout switch moves into the Filters popover and the zoom buttons stay.
- **A legend that is also a type filter**: one pill per node kind with its colour, its shape and the number of nodes of that kind that pass the other filters. Selecting a pill shows or hides the kind (`aria-pressed`); a double click shows only that kind. A hidden pill is dashed and struck through, so the state does not depend on the colour.
- **A canvas of fixed height** (`clamp(380px, 62vh, 640px)`, 360 to 520 px on a phone). The graph is fitted inside it; it never makes the page taller. Drag to pan, Ctrl or Cmd with the wheel (or a trackpad pinch) to zoom around the pointer, and a plain wheel still scrolls the page. On a touch screen the page scrolls until the picture is zoomed, then a drag pans it.
- **A detail panel**: a column beside the canvas when the explorer is 880 px wide or more, an overlay on the right of the canvas below that, and a bottom sheet inside the explorer when it is 560 px wide or less (a container query, so the same rule applies inside a narrow card on a wide screen). Sections are Properties, the host's own sections (evidence, source), Connected to (every connection selects that node, its relation selects the edge) and the host's actions.
- **A list view** with the same filters: a table of the nodes (name, type, links, weight, plus the host's columns) and a table of the relations (from, relation, to, weight). Both sort, page at 20 rows and select a row with Enter, and a selection opens the same panel. It is the primary path for keyboard and screen reader use and for graphs larger than the cap.
- **A status line** (a polite live region): the counts, or "Showing the 120 largest of 1500 nodes" with a **Show 80 more** button and a link to the list.

### How a node and an edge look

| Aspect | Rule |
| --- | --- |
| Colour | Eight slots, the Okabe-Ito colour-blind safe set, one value for the light theme and one for the dark theme (`--lari-graph-slot-0` to `7` in `graphExplorer.css`). Every node also has an outline in the text colour, so its border keeps 3:1 against both surfaces. |
| Shape | One shape per slot (circle, square, diamond, triangle, cross, hexagon, star, pentagon). A kind is recognised without its colour. |
| More than eight kinds | The ninth kind onward reuses a slot as a hollow variant (tinted fill, thick border). Past sixteen kinds, group the tail into "Other" in the adapter. |
| Size | By `size` or `weight` (square-root scaled between 7 and 19 px), else by degree. |
| Edge | Thickness by `weight`; a line pattern per edge kind (solid, dashed, dotted, dash-dot); an arrow for the direction (`directed: false` draws none); parallel and opposite edges bend apart; a self-link is a small loop. |
| Label | Under the node, with a halo in the surface colour, cut at 20 characters (34 for the pinned or hovered node). Only the labels that do not collide with a higher priority one are drawn; the rest stay in the node's accessible name and tooltip. The relation text of an edge shows when it is hovered or selected. |
| Hover and selection | Hovering or focusing a node dims everything but its neighbourhood. Clicking pins the selection (a ring in the primary colour); clicking the background or pressing Escape clears it. |
| Motion | Only short opacity transitions; they are off under `prefers-reduced-motion`. The layout is computed once and does not animate. |

## The neutral model

```ts
interface GraphNode<TMeta = unknown> {
  id: string;            // unique in the model
  label: string;         // cut on the canvas, complete in the list and the panel
  kind: string;          // colour, shape, legend and filter
  weight?: number;       // size, the minimum-weight filter, sorting
  size?: number;         // overrides the weight for the drawn size only
  description?: string;  // searched, and shown in the panel
  meta?: TMeta;          // the host's data, handed back to its renderers
}

interface GraphEdge<TMeta = unknown> {
  id: string;
  source: string;
  target: string;
  kind?: string;         // relation type (default "related")
  label?: string;        // the text of the relation
  weight?: number;       // line thickness
  directed?: boolean;    // default true
  meta?: TMeta;
}

interface GraphModel<N, E> { nodes: readonly GraphNode<N>[]; edges: readonly GraphEdge<E>[] }
```

Duplicate ids and edges to a node the model does not have are dropped (`sanitizeGraph`).

## Using it in a screen

```tsx
<GraphExplorer<MyNodeMeta, MyEdgeMeta>
  model={model}                       // memoised: a new object re-lays the graph out
  kinds={{ Document: { label: 'Document', slot: 7, shape: 'square' } }}
  edgeKinds={{ mentions: { label: 'Mentions' } }}
  formatCount={formatNumber}
  ariaLabel="Returns policy and its entities"
  renderNodeDetail={({ node, connections }) => ({ properties, sections, actions })}
  renderEdgeDetail={({ edge, source, target }) => ({ sections })}
  emptyState={<GraphEmptyState />}
/>
```

`GraphExplorerProps` (all optional except `model`):

| Prop | Purpose |
| --- | --- |
| `kinds`, `edgeKinds` | Names and pins per kind: `label`, `slot` (colour slot 0 to 7, or line pattern 0 to 3 for an edge kind) and `shape`. A kind without a definition is assigned a free slot, the commonest kind first, and keeps it while the filters change. |
| `nodePredicate`, `edgePredicate` | The host's own filters on top of the neutral ones. Pass a stable function (`useCallback`). `extraFilterCount` adds to the badge of the Filters button. |
| `filterExtra`, `onResetExtraFilters` | Controls added at the end of the Filters popover (user, agent, date range, confidence) and the callback that clears them when "Reset filters" is pressed. |
| `toolbarLeading`, `toolbarTrailing` | Host controls before the search and at the end of the toolbar, for example the "Memory map" and "Entities and relations" switch. |
| `renderNodeDetail`, `renderEdgeDetail` | Return `{ subtitle, properties: [{ label, value }], sections: [{ key, title, content }], actions }` or null. The panel itself adds the kind, the weight, the connection count and the connections. A quote of evidence is a section; `lari-graph-detail__quote` styles a block quote for it. |
| `nodeColumns`, `edgeColumns` | Extra antd columns of the list view. |
| `labels` | A partial override of every text (`GraphExplorerLabels`; the defaults are English). Pass a constant object. |
| `initialView`, `initialLayout`, `nodeLimit` | Starting view (`graph`, `list`), layout (`force`, `clusters`) and the node cap (default 120). |
| `selection`, `onSelectionChange` | Controlled selection (`{ type: 'node' | 'edge', id }`), for a screen that keeps it in the address. |
| `loading`, `emptyState`, `notice` | The loading placeholder, what shows when the model has no node, and a line under the canvas. |

To build a variant instead of using the whole composition, use the parts around `useGraphExplorer(model, options)`, which returns the filters and their setters, the selection, the view and layout, the filtered `view`, the capped `drawn` set, the `legend` with counts and the styles of the kinds: `GraphToolbar`, `GraphFilterPanel`, `GraphLegend`, `GraphCanvas` (with a `handleRef` for zoom and fit), `GraphListView`, `GraphDetailPanel` and `GraphDetailSection`. The pure functions (`filterGraph`, `legendEntries`, `capGraph`, `layoutGraph`, `pickVisibleLabels`, `fitViewport`) are exported too and tested without a DOM.

## Filters

`GraphFilters` is `{ search, hiddenNodeKinds, hiddenEdgeKinds, minWeight }`. A node stays when its kind is not hidden, its weight reaches `minWeight` (a node without a weight stays) and the host predicate keeps it. A **search** ignores case and accents and matches the label and the description; the matches stay together with their direct neighbours, which are drawn lighter, so a match keeps its links. An edge stays when both ends stay, its kind is not hidden and the host predicate keeps it. The legend counts apply every filter except the hidden kinds, so a hidden kind still shows how many nodes it would bring back. The same view feeds the canvas and the list.

## Large graphs

The canvas draws at most 120 nodes at first: the selected node, then the search matches, then the nodes with the most weight and links (weight and degree count the same, so the hubs and the links between them survive). The edges between the drawn nodes stay. **Show 80 more** raises the limit to a hard cap of 400 nodes; past it the status line points to the list view, which is paged and not capped. The force layout is a fixed-iteration Fruchterman-Reingold with a deterministic start, so the same data gives the same picture; it needs no worker and no dependency (400 nodes lay out in well under a second). A graph of thousands of nodes needs a server-side limit or a neighbourhood query before it reaches the kit, and the host should say so in `notice`.

## Accessibility rules

- The canvas is one `group` with one tab stop (roving focus). Arrow keys move to the nearest node in that direction, Enter or Space selects, Escape clears, plus and minus zoom, zero fits. Every node is a `button` named "label, kind, N connections" with `aria-pressed`. The instructions are in an `aria-describedby` paragraph.
- Information is never carried by colour alone: shape, outline, line pattern, the label and `aria-pressed` say the same thing.
- The list view and the detail panel are the accessible path to everything on the canvas, including the relations, which the canvas offers by pointer only (and from the connections list of a node).
- Focus is visible on every control (a dashed ring on a focused node). On a phone, tap targets of the panel are 44 px.
- Text on the canvas is 12 px or larger.
- No inline styles: geometry goes in SVG attributes, colours come from `data-slot`, `data-variant` and `data-pattern` mapped in the stylesheet.

## Adding a node kind

Nothing to register. Return the new `kind` string on the nodes. To name it, pin its colour or shape, add it to `kinds`: `{ Decision: { label: 'Decisions', slot: 2, shape: 'diamond' } }`. Keep the slot of a kind stable across screens so a type has the same colour everywhere. A new colour is added to `graphExplorer.css` as `--lari-graph-slot-N` for both themes and must keep 3:1 against the canvas surface or rely on the outline; change the slot count in `palette.ts` and its test together.

## The RAG adapter

[`RagGraphExplorer.tsx`](../../frontend/packages/web/src/features/admin-rag/RagGraphExplorer.tsx) and [`ragGraphModel.ts`](../../frontend/packages/web/src/features/admin-rag/ragGraphModel.ts) are the whole RAG side. `buildRagGraphModel` maps `GET /api/admin/rag/documents/{id}/graph` to a node for the document (kind `Document`, a grey square, drawn larger than any entity and with no weight of its own), a node per entity (kind = the entity type, weight = mentions) and a `mentions` edge from the document to each. The API returns no links between entities, so the picture is a star; the legend, the type filter and the list view are what make 25 entities easy to read. The detail panel of an entity has an **Open in the graph explorer** button when the screen has that action. The API usage did not change.

The Entities mode uses a second, equally small adapter: [`RagEntityNeighborhood.tsx`](../../frontend/packages/web/src/features/admin-rag/RagEntityNeighborhood.tsx) with `buildRagEntityModel` maps `GET /api/admin/graph/entities/{id}` to the entity in the middle and one undirected `shared` edge per neighbour, weighted by the chunks that mention both. A neighbour's detail panel has **Open this entity**, which selects it through the address like a click on the table. The table of neighbours stays beside the picture.

## For the memory graph

A memory screen with the two modes "Memory map" and "Entities and relations" maps memories and entities to nodes (`kind` = memory type or entity type, `weight` = confidence or importance, `meta` = owner, date, evidence quote) and relations to edges. Per the contract above it needs no new component:

- The mode switch goes in `toolbarLeading`; user, agent, tag, date range and confidence go in `filterExtra`, with a `nodePredicate` and `extraFilterCount`; entity type and relation type are the legend and the popover chips already.
- The evidence quote is a section of `renderNodeDetail` (or `renderEdgeDetail` for a relation): `{ key: 'evidence', title: 'Evidence', content: <blockquote className="lari-graph-detail__quote">…</blockquote> }`.
- Extra list columns (owner, date) go in `nodeColumns`.
- The gallery page `lari-graph-explorer` has a "Memory-like" case that does exactly this on synthetic data.

## Reviewing it

The design system gallery has the page `#/lari-graph-explorer` with the cases small (8 nodes), medium (150), large (1500, hits the cap), one node, empty, long labels in Portuguese and English, loading and a memory-like example (`?case=large` in the address picks one). Run `npm run dev` in `frontend/apps/gallery`.

## Tests

`tests/ui/features/graph-explorer` covers the model (sanitising, the filters, the search with accents, legend counts, the cap, connections, sizing), the palette, the layout (determinism, no overlapping nodes at 150, the time for 400, fit, zoom, label collisions, arrow keys), and the composition (legend as filter, search, selection, the panel and its slots, keyboard, the list view, empty and no-match states, loading, one node, the 1500 node cap with Show more, host predicate, label overrides). `tests/ui/features/admin-rag/RagGraphTab.test.tsx` covers the adapter.
