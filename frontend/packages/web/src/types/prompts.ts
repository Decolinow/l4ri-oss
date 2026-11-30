export interface AdminPrompt {
  key: string;
  displayName: string;
  description: string | null;
  content: string;
  ownerModule: string;
  tags: string[];
  isEnabled: boolean;
  version: number;
  tenantId: string;
  createdAt: string;
  updatedAt: string;
  updatedBy?: string | null;
  isShared: boolean;
}
