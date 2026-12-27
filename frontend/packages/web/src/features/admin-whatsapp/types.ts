export type WhatsAppMode = 'off' | 'simulator' | 'meta';

export type WhatsAppAudience = 'team' | 'public';

/** `GET api/admin/channels/whatsapp/unknown-senders`. */
export interface WhatsAppUnknownSenders {
  messages: number;
  lastAt?: string | null;
}

export interface WhatsAppSecretView { key?: string | null; set: boolean }

/** `GET api/admin/channels/whatsapp/settings`. */
export interface WhatsAppSettings {
  mode: WhatsAppMode;
  phoneNumberId?: string | null;
  wabaId?: string | null;
  graphApiVersion?: string | null;
  routerAgentId?: string | null;
  accessToken: WhatsAppSecretView;
  appSecret: WhatsAppSecretView;
  verifyToken: WhatsAppSecretView;
  fromHost: boolean;
  /** Who the number answers; null keeps the server's configuration. */
  audience?: WhatsAppAudience | null;
  updatedAt?: string | null;
  updatedBy?: string | null;
}

export interface WhatsAppConnectionResult {
  ok: boolean;
  message: string;
  verifiedName?: string | null;
  nameStatus?: string | null;
  qualityRating?: string | null;
}

export type SenderLinkState = 'Active' | 'AwaitingConfirmation' | 'Paused' | 'Revoked';

/** An entry of `GET api/admin/channels/sender-links`. */
export interface SenderLink {
  id: string;
  channel: string;
  channelAccountId: string;
  senderId: string;
  userId: string;
  createdBy: string;
  createdAt: string;
  revoked: boolean;
  revokedBy?: string | null;
  revokedAt?: string | null;
  state: SenderLinkState;
  confirmedAt?: string | null;
  lastSeenAt?: string | null;
  canConverse?: boolean;
  canReceiveNotices?: boolean;
  canApproveLow?: boolean;
  canApproveMedium?: boolean;
  validUntil?: string | null;
}

/** The account the simulator uses when no phone number id is saved. */
export const SIMULATOR_ACCOUNT_ID = '100000000000001';

export const accountIdOf = (settings: WhatsAppSettings): string | null =>
  settings.phoneNumberId || (settings.mode === 'simulator' ? SIMULATOR_ACCOUNT_ID : null);

export type WhatsAppApprovalChoice = 'low' | 'medium' | 'console';

export interface WhatsAppRulesBody {
  approvalsEnabled: boolean;
  replyWindowMinutes: number;
  toolChoices: Record<string, WhatsAppApprovalChoice>;
  notifyApprovals: boolean;
  notifyReviews: boolean;
  notifySpend: boolean;
  notifyVideoFailures: boolean;
  notifyPublishFailures: boolean;
  dailySummary: boolean;
  dailySummaryHour: number;
  quietFromHour: number;
  quietToHour: number;
  monthlyCap: number;
  warningPercent: number;
  freeServiceMessages: number;
  servicePrice: number;
  utilityPrice: number;
  authenticationPrice: number;
  marketingPrice: number;
  messagesPerMinute: number;
  messagesPerDay: number;
}

/** `GET api/admin/channels/whatsapp/rules`. */
export interface WhatsAppRulesView {
  rules: WhatsAppRulesBody;
  /** `label` is for people; `toolName` only names the choice when saving. */
  tools: { toolName: string; label: string; choice: WhatsAppApprovalChoice; locked: boolean }[];
  /** False or absent when this installation keeps the notice choices but sends no notice. */
  noticesSent?: boolean;
  spend: { spent: number; committed: number; cap: number; currency: string; freeServiceUsed: number };
  updatedAt?: string | null;
}
