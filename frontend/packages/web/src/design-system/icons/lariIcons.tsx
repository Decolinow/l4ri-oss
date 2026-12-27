import type { ComponentType } from 'react';
import {
  ApartmentOutlined,
  ApiOutlined,
  AuditOutlined,
  BarChartOutlined,
  BulbOutlined,
  CodeOutlined,
  ControlOutlined,
  CopyOutlined,
  DashboardOutlined,
  DatabaseOutlined,
  DollarOutlined,
  FieldNumberOutlined,
  FileSearchOutlined,
  GlobalOutlined,
  IdcardOutlined,
  KeyOutlined,
  LockOutlined,
  MessageOutlined,
  NodeIndexOutlined,
  PictureOutlined,
  ProfileOutlined,
  RobotOutlined,
  SafetyCertificateOutlined,
  SearchOutlined,
  SettingOutlined,
  TagsOutlined,
  ToolOutlined,
  UnorderedListOutlined,
} from '@ant-design/icons';

/**
 * The icon registry: one icon per concept. A concept never borrows the glyph of another one (a terminal prompt for
 * "parameters", the hierarchy glyph for "policy", a lightbulb for three different things, a magnifier for secrets), so a
 * glyph always means the same thing wherever it appears. Add a concept here before using a new glyph; the registry test
 * fails when two concepts share a glyph.
 */
export const lariIcons = {
  agent: RobotOutlined,
  /** The agent tree only. A policy or a tenant never uses it. */
  topology: ApartmentOutlined,
  policy: SafetyCertificateOutlined,
  secret: KeyOutlined,
  /** Health and runtime state (the Status tab). Analytics own the bar chart. */
  status: DashboardOutlined,
  analytics: BarChartOutlined,
  settings: SettingOutlined,
  regional: GlobalOutlined,
  /** Images attached to a message and how they are analyzed. */
  image: PictureOutlined,
  /** Context and prompt-context settings (not the gear, which means Settings). */
  context: ProfileOutlined,
  /** What the assistant remembers about people. */
  memory: BulbOutlined,
  knowledge: DatabaseOutlined,
  graph: NodeIndexOutlined,
  /** A price or a money budget. */
  money: DollarOutlined,
  /** A token budget or any count of tokens. */
  tokens: FieldNumberOutlined,
  /** Request parameters and model parameters. */
  parameters: ControlOutlined,
  headers: UnorderedListOutlined,
  authentication: LockOutlined,
  /** A code or template body (the only use of the terminal glyph). */
  code: CodeOutlined,
  /** Opening a trace or a record to inspect it. */
  inspect: FileSearchOutlined,
  audit: AuditOutlined,
  search: SearchOutlined,
  tool: ToolOutlined,
  api: ApiOutlined,
  conversation: MessageOutlined,
  labels: TagsOutlined,
  /** An access profile: a named set of permissions a person holds. */
  accessProfile: IdcardOutlined,
  /** Copying a record into a new one (clone an access profile). */
  clone: CopyOutlined,
} as const satisfies Record<string, ComponentType>;

export type LariIconConcept = keyof typeof lariIcons;

/** The icon component of a concept, for `const Icon = lariIconFor('secret')`. */
export function lariIconFor(concept: LariIconConcept): ComponentType {
  return lariIcons[concept];
}
