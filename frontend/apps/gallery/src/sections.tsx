import React from 'react';
import { TokensColors, TokensScale } from './tokenspage';
import { Typo, Buttons, Forms, Feedback, DataDisplay, NavOverlays } from './foundations';
import * as C from './components';
import * as L from './layouts';
import * as P from './composed';
import { FormSystem } from './forms';
import { GraphExplorerGallery } from './graphExplorer';

export interface Section { id: string; title: string; render: React.ComponentType; bare?: boolean }
export const sections: Section[] = [
  { id: 'tokens-colors', title: 'Tokens: colours + contrast', render: TokensColors },
  { id: 'tokens-scale', title: 'Tokens: type, spacing, radii, shadows', render: TokensScale },
  { id: 'foundations-typography', title: 'Foundations: Typography', render: Typo },
  { id: 'foundations-buttons', title: 'Foundations: Buttons', render: Buttons },
  { id: 'foundations-forms', title: 'Foundations: Form controls', render: Forms },
  { id: 'foundations-feedback', title: 'Foundations: Feedback (Alert, Progress, Skeleton, Result, notifications)', render: Feedback },
  { id: 'foundations-data-display', title: 'Foundations: Tag, Badge, Table, Card, Collapse, Steps', render: DataDisplay },
  { id: 'foundations-nav-overlays', title: 'Foundations: Menu, Tabs, Tooltip, Popover', render: NavOverlays },
  { id: 'lari-alerts-states', title: 'Lari: Alert, ErrorState, EmptyState, Loading', render: C.Alerts },
  { id: 'lari-states', title: 'Lari: ErrorState by cause, EmptyState with action', render: C.States },
  { id: 'lari-approval-card', title: 'Lari: paused tool-call approval card (sentence, arguments, Deny and Approve)', render: C.ApprovalCard },
  { id: 'lari-status', title: 'Lari: StatusTag, BadgeCount, humanize', render: C.Status },
  { id: 'lari-cards', title: 'Lari: AdminCard, MetricCard, ExpandableCard, TableTitle, CodeBlock', render: C.Cards },
  { id: 'lari-forms', title: 'Lari: Form*, EntitySelect, MultiSelect, ChoiceGroup, SettingToggle, RepeatableFieldList', render: C.FormsC },
  { id: 'lari-form-system', title: 'Lari: Form system (FormField, FormGrid, FormSection, FormFooter) in both densities', render: FormSystem },
  { id: 'lari-data-table', title: 'Lari: DataTable', render: C.Tables },
  { id: 'lari-adaptive-lists', title: 'Lari: DataTable adaptive lists (record rows, priority table, master-detail, states) at console container widths', render: C.AdaptiveLists },
  { id: 'lari-row-actions', title: 'Lari: RowActions (inline, overflow, disabled, confirm) and DataTable rowActions', render: C.RowActions },
  { id: 'lari-filter-tabs-workflow', title: 'Lari: FilterBar, Tabs, ApprovalWorkflow', render: C.FilterTabs },
  { id: 'lari-audit-trail', title: 'Lari: AuditTrailPanel', render: C.Audit },
  { id: 'lari-graph-explorer', title: 'Lari: Graph explorer (canvas, legend, filters, detail panel, list view) on synthetic graphs', render: GraphExplorerGallery },
  { id: 'lari-charts', title: 'Lari: Charts', render: C.Charts },
  { id: 'lari-modal-default', title: 'Lari: Modal (default, subtitle, footer)', render: C.ModalDefault, bare: true },
  { id: 'lari-modal-wide-error', title: 'Lari: Modal (wide + local error)', render: C.ModalWideError, bare: true },
  { id: 'lari-modal-context-error', title: 'Lari: Modal (long title + context error)', render: C.ModalContextError, bare: true },
  { id: 'lari-confirm-danger', title: 'Lari: useLariConfirm (danger)', render: C.Confirm, bare: true },
  { id: 'lari-confirm-safe', title: 'Lari: useLariConfirm (non-danger)', render: C.ConfirmSafe, bare: true },
  { id: 'lari-drawer-default', title: 'Lari: Drawer (footer)', render: C.DrawerDefault, bare: true },
  { id: 'lari-drawer-wide', title: 'Lari: Drawer (wide, long title)', render: C.DrawerWide, bare: true },
  { id: 'layout-real-chrome', title: 'Layout: FrontendApplicationLayout (the real app chrome, mock auth)', render: L.RealChrome, bare: true },
  { id: 'layout-chat-empty', title: 'Layout: chat screen, new conversation (mock data)', render: L.ChatEmpty, bare: true },
  { id: 'layout-chat-conversation', title: 'Layout: chat screen, open conversation (mock data)', render: L.ChatConversation, bare: true },
  { id: 'layout-pageheader', title: 'Layout: LariPageHeader variants', render: L.PageHeaders },
  { id: 'composed-table-page', title: 'Composed: table + filter bar page', render: P.TablePage },
  { id: 'composed-settings-page', title: 'Composed: settings form page', render: P.SettingsPage },
  { id: 'composed-dashboard', title: 'Composed: dashboard of metrics + charts', render: P.Dashboard },
];
