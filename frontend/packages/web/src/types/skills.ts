export type SkillSourceFormat = 'Native' | 'ImportedMarkdown';

export interface AdminSkill {
  key: string;
  displayName: string;
  description: string;
  instructions: string;
  allowedTools: string[];
  ownerModule: string;
  tags: string[];
  isEnabled: boolean;
  version: number;
  tenantId: string;
  sourceFormat: SkillSourceFormat;
  createdAt: string;
  updatedAt: string;
  updatedBy?: string | null;
  isShared: boolean;
}

export interface SkillImportResult {
  fileName: string;
  success: boolean;
  key?: string;
  warnings?: string[];
  error?: string;
}
