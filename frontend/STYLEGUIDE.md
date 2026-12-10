# Frontend style and component guide

This guide applies to the shared web package, the OSS host, and the design system gallery. Product screens should use the shared components and tokens so that forms, spacing, feedback, and responsive behavior stay consistent across modules.

## Component boundaries

- Put reusable primitives and common interaction patterns in `packages/web/src/design-system/components` and export them through the existing public UI entry point.
- Keep domain workflows in their feature folders. Extract a component when it owns a meaningful interaction, repeated layout, or cohesive visual state; avoid one-off wrappers that only rename a `div`.
- Keep `apps/oss-web` as the host composition layer. Do not copy shared controls into the host.
- Keep `apps/gallery` as synthetic examples of the shared system. It may use gallery-scoped classes, but it should render the same exported components that product screens use.
- Prefer `LariForm`, `LariFormField`, and the shared input/select components for aligned labels, help, validation, and consistent control sizing. Use Ant Design components only when the shared design system does not provide the needed behavior.

## Styling rules

- Do not add JSX `style` attributes, React `style` props, or component APIs that accept a `style` prop. Use a named CSS class instead.
- Put shared application rules in `packages/web/src/app/App.css` or the relevant design-system stylesheet. Put gallery-only rules in `apps/gallery/src/gallery.css`. Prefix selectors with `lari-` or `gallery-` to prevent collisions.
- Use a class for a stable visual state and a `data-*` attribute for a finite variant, such as `data-status="error"`. Keep the allowed values explicit and define their mapping in CSS.
- Read theme values from the existing Ant Design/LARI theme. Use the documented theme CSS variables or semantic classes; do not duplicate theme-specific colors in feature components.
- For continuous data that must be drawn dynamically, use native SVG presentation/geometry attributes (such as `fill`, `stroke`, `width`, `height`, and `rx`) with accessible labels. Do not generate a `style` object to pass the value into the DOM.
- An object named `style` inside a chart-library specification, such as a G2 mark configuration, is chart data and not a DOM style prop. Keep that object within the chart configuration and do not spread it onto an element.
- Avoid styles that depend on tag order or broad element selectors. Use a component-scoped class and keep layout rules next to that component's feature stylesheet.

## Theme and navigation

- The dark palette lives in `lariDarkColorTokens` (`design-system/tokens/tokens.ts`) and is the only place that defines dark colours: three surface layers (`colorBgLayout` page, `colorBgContainer` sidebar, header, cards and tables, `colorBgElevated` modals, drawers, dropdowns and popovers), the text ramp, borders and the status colours. `tests/ui/design-system/theme/tokenContrast.test.ts` asserts WCAG AA (4.5:1) for the text and surface pairs of both themes; edit a token and the test says which pair broke.
- Prefer theme variables to literal colours in a stylesheet: use the legacy aliases (`--ink-*`, `--brand-*`, `--white`, `--line`) or the antd variables (`--ant-color-*`). `--white` is the card surface, not the colour white: use `--on-brand` for a label on a brand-coloured fill. The aliases are declared on the app root and on every portal root (modals, drawers, dropdowns, popovers, tooltips); add a new portal root to that list in `App.css` and to `tests/ui/design-system/theme/legacyTokenScope.test.ts`.
- The sidebar is one fixed width: the `Sider` is 264 px from 992 px up and collapses to nothing below it (the header menu button opens the same navigation in a drawer); it never sizes to its content. When taking full-page screenshots, do not use `captureBeyondViewport`: Chrome briefly sets `innerWidth` to 1 while capturing, the sidebar trips its breakpoint and the shot catches it mid-transition at a partial width. Resize the viewport to the content height and take a plain screenshot instead.
- The navigation menu is one shared component (`FrontendNavigationSidebar`): item height, radius, icon size and gap, selected and hover fills are `Menu` tokens in `lariThemeConfig.ts`; indentation is `inlineIndent`; the remaining rules are the `.lari-nav-menu` and `.frontend-navigation-sidebar__*` classes in `App.css`. Keep an `aria-label` equal to the visible label on every navigation entry.

## Layout, forms, and accessibility

- Use shared layout components and CSS Grid/Flexbox for alignment. Keep form labels, control widths, field gaps, and validation messages aligned through the shared form components.
- Build every form from `LariFormField` (label, control, hint, error), `LariFormToggleField` (a checkbox or switch as a field), `LariFormGrid` (`columns` 1 to 4, or `auto` for an options row), `LariFormSection` (`variant="card"` for a framed group) and `LariFormFooter`. Controls are `LariFormInput`, `LariFormSelect`, `LariFormNumber`, `LariFormTextarea` and `LariMultiSelect`: they share one height, `var(--ant-control-height)`, so never hard-code a control height or restyle the inner inputs of an antd control with an element selector (`.row input`). See [Form layout system](../docs/frontend/forms.md).
- Visual system for list and overview screens. Spacing comes from `--lari-space-1..6` (4, 8, 12, 16, 24, 32 px); a page body is a column with a `--lari-space-4` gap (`.lari-page-body`), never per-block margins. A list is a `LariDataTable`: in `layout="rows"` the rows share one set of column tracks (subgrid), so the title, each field, the status tag and the actions sit at the same x on every row; a row with no value for a field keeps its empty cell. Put filters in the `filters` slot and Refresh or the primary action in `toolbarExtra`: the toolbar is one wrapping line (search left, filters and sort grouped, actions right). A row of KPI cards is a `LariMetricGrid` of `LariMetricCard`s (equal widths filling the row, one height, 4 / 2 / 1 columns by the grid's own width); two or three panels side by side are a `LariCardGrid`; labelled filter controls are a `LariFilterRow` of `LariFilterField`s. Do not lay these out with `Flex wrap` or fixed card widths. Filters that must stay usable on a narrow page lay out by their own container, not by the window (see the run filters: one line with a 9.5 rem minimum per select, then a full-width search over a grid of 10 rem selects, then one column). When a toolbar is narrower than 1100 px the search and the actions share the first line and the filters take the second, so the actions are never alone on a line. A toolbar whose only filter is the sort control keeps the sort on the line of the search (`lari-dt-toolbar__filters--sort-only`) instead of giving it a line of its own. In the two-line record row (520 to 859 px) the fields share lines of at least 160 px and `auto-fit` drops the unused tracks, so one or two long fields (a description) take the whole line. A date in a record-row field is the day on one line with the full instant in the tooltip, not a date and a time that wrap; a machine id in a detail row is a `LariIdCell` too. A machine identifier in a list (a production id, a user id) is a `LariIdCell`: monospace, one line, shortened in the middle, with the full value in the tooltip and on the copy control; never let an id break mid-token. A value that is a money amount or a number stays on one line. Nothing inside a card, a day cell or a tab bar scrolls on its own: the page scrolls.
- A chip list (`.catalog-chips`) stays inside its cell: a long tag shortens with an ellipsis and carries the full text in its tooltip, so it never runs under the row actions. A dotted identifier (a permission name) in a detail row offers a line break after each dot and is never split inside a word.
- Define responsive changes in CSS media queries. Check narrow widths for wrapping, clipped content, and horizontal page overflow.
- Tap targets: at 576 px and below, primary actions are at least `var(--lari-touch-target)` (44 px) on both axes; use the token, never a literal. For a coarse pointer or a window up to 768 px the data-table controls (`--lari-dt-target`) and the shared small controls (copy chips, pagination items and arrows, the page-size select, number-input steppers, which sit side by side, and both levels of tab strip) are 44 px too; desktop sizes are unchanged, and `tests/ui/design-system/touchTargets.test.ts` pins these rules. Dialogs go through `LariModal`, `LariDrawer` or `useLariConfirm`, which wrap Tab and return the focus to the opener; do not build a dialog from a bare antd `Modal`.
- Preserve visible focus, keyboard interaction, semantic labels, and sufficient contrast. Decorative SVGs should be hidden from assistive technology; informative SVGs need a role and accessible label.
- Keep class names descriptive. Use component names and intent (`lari-admin-card__description`, `gallery-token-swatch-row`) rather than generated or presentation-only names in shared product code.

## Validation

From `frontend/`:

```bash
npm run check:no-inline-styles --prefix packages/web
npm test --prefix packages/web
npm run check:boundary --prefix packages/web
npm run build --prefix apps/oss-web
npm run build --prefix apps/gallery
```

The no-inline-styles check parses TSX in all three source roots and fails on any JSX `style` attribute. Run the gallery screenshots in light and dark themes at desktop and mobile widths when changing shared components or gallery layouts (`node scripts/capture.mjs <outDir>` in `apps/gallery`; see the [gallery README](apps/gallery/README.md)). `npm test --prefix packages/web` also runs the native-control and font-size guards (`tests/app/frontend/nativeControls.test.mjs`, `tests/app/frontend/fontSizeGuard.test.mjs`); the module architecture is in the [frontend guide](../docs/frontend/index.md).

UI tests run in jsdom, where `getByRole(..., { name })` computes the accessible name of every node of an antd tree and is the usual reason a test takes seconds. Prefer `getByText`, `getByLabelText` or a `within(...)` scope for plain lookups and keep `getByRole` for the assertion that is about the role. Never chain a `.catch` fallback on a `findBy*` query: `asyncUtilTimeout` is 15 s, so a query that never matches waits all of it before the fallback runs.
