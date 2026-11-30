export type PlaceholderSourceKind = 'Fixed' | 'EnvironmentVariable' | 'ToolResult';

export interface AdminPlaceholder {
  name: string;
  description?: string | null;
  source: PlaceholderSourceKind;
  value?: string | null;
  toolName?: string | null;
  toolArguments: string;
  defaultValue?: string | null;
  tenantId: string;
  isShared: boolean;
}

export type AdminReadOnlyPlaceholderSource = 'System' | 'Runtime';

export interface AdminReadOnlyPlaceholder {
  name: string;
  description: string;
  ownerModule: string;
  source: AdminReadOnlyPlaceholderSource;
  isReadOnly: true;
}

export interface AdminPlaceholderCatalog {
  registered: AdminPlaceholder[];
  system: AdminReadOnlyPlaceholder[];
  runtime: AdminReadOnlyPlaceholder[];
}
