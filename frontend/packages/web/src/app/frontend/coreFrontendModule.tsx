import React, { useMemo, useState } from 'react';
import { planAttentionCount } from './planAttention';
import { holdsPermission, PERMISSIONS } from '../../features/admin/adminPermissions';
import { lazyScreen } from './lazyScreen';
import { VOICE_LINKING_FLAG } from './voiceLinking';
import { canAccessAdmin, hasPermission, RUNS_READ_ALL_PERMISSION } from '../../features/admin/accessControl';
import { useAuth } from '../AuthContext';
import { useFrontendHost } from './frontendHostContext';
import type { FrontendContext, FrontendScreenProps, LariFrontendModule } from './frontendContracts';
import { msg, t } from '../../i18n';

// Each screen is a file of its own, downloaded the first time its route opens.
const LariChat = lazyScreen(() => import('../../pages/ChatPage/LariChat'), 'default');
const RunTraceView = lazyScreen(() => import('../../features/trace/RunTraceView'), 'RunTraceView');
const RunHistoryPage = lazyScreen(() => import('../../features/trace/RunHistoryPage'), 'RunHistoryPage');
const PlanListPage = lazyScreen(() => import('../../features/plans/PlanListPage'), 'PlanListPage');
const PlanDetailPage = lazyScreen(() => import('../../features/plans/PlanDetailPage'), 'PlanDetailPage');
const AlexaPage = lazyScreen(() => import('../../features/alexa/AlexaPage'), 'AlexaPage');
const ApprovalsPage = lazyScreen(() => import('../../features/approvals/ApprovalsPage'), 'ApprovalsPage');
const PreferencesPage = lazyScreen(() => import('../../features/preferences/PreferencesPage'), 'PreferencesPage');

/**
 * The address of a new conversation. The root address opens the chat unless the host names a landing route, and then the
 * root is that route, so a new conversation lives at `/chat`.
 */
const APPROVALS_PATH = '/approvals';

function useNewChatPath(): string {
  return useFrontendHost().homePath ? '/chat' : '/';
}

/** Where a conversation was opened from (`?from=approvals`): a short lowercase word, never free text. */
function readChatOrigin(): string | null {
  if (typeof window === 'undefined') return null;
  const origin = new URLSearchParams(window.location.search).get('from')?.trim().toLowerCase() ?? '';
  return /^[a-z][a-z0-9-]{0,31}$/.test(origin) ? origin : null;
}

function ChatScreen({ navigate, params }: FrontendScreenProps) {
  const { profile } = useAuth();
  const newChatPath = useNewChatPath();
  const host = useFrontendHost();
  const getRunHeaders = host.chat?.getRunHeaders;
  // Read once per conversation address: opening another conversation (or starting one) drops `?from=`, so the link goes too.
  const origin = useMemo(readChatOrigin, [params.sessionId]);
  const hostLink = origin ? host.chat?.getReturnLink?.(origin) : undefined;
  const returnLink = hostLink
    ?? (origin === 'approvals' && host.registry?.resolveRoute(APPROVALS_PATH, host.context)
      ? { label: t('Back to Approvals'), path: APPROVALS_PATH }
      : undefined);
  const ceilingPath = host.chat?.spendCeilingPath;
  const canOpenAdmin = canAccessAdmin(profile?.roles, profile?.permissions);

  return (
    <LariChat
      onOpenAdmin={canOpenAdmin ? () => navigate('/admin') : undefined}
      onOpenPreferences={() => navigate('/preferences')}
      onOpenHome={host.homePath ? () => navigate('/') : undefined}
      onOpenSpendCeiling={ceilingPath && host.registry?.resolveRoute(ceilingPath, host.context) ? () => navigate(ceilingPath) : undefined}
      returnLink={returnLink ? { label: returnLink.label, onClick: () => navigate(returnLink.path) } : undefined}
      initialSessionId={params.sessionId}
      getRunHeaders={getRunHeaders}
      onCancelMediaJob={host.chat?.onCancelMediaJob}
      suggestions={host.chat?.suggestions}
      contextLabel={host.chat?.getContextLabel?.()}
      isAutomaticTest={host.chat?.isAutomaticTest}
      agentChoice={host.chat?.agentChoice}
      onSessionChange={(sessionId, options) => navigate(sessionId ? `/chat/${encodeURIComponent(sessionId)}` : newChatPath, options)}
      onOpenRun={(runId) => navigate(`/runs/${encodeURIComponent(runId)}`)}
      onOpenPlan={(planId) => navigate(`/plans/${encodeURIComponent(planId)}`)}
    />
  );
}

function PreferencesScreen() {
  return <PreferencesPage />;
}

function AlexaScreen() {
  return <AlexaPage />;
}

function RunTraceScreen({ navigate, params }: FrontendScreenProps) {
  const { apiFetch } = useAuth();
  const runId = params.runId;
  if (!runId) return null;

  const decideApproval = async (targetRunId: string, toolCallId: string, approved: boolean, reason?: string) => {
    const action = approved ? 'approve' : 'reject';
    const response = await apiFetch(
      `/api/lari/runs/${encodeURIComponent(targetRunId)}/approvals/${encodeURIComponent(toolCallId)}/${action}${reason ? `?reason=${encodeURIComponent(reason)}` : ''}`,
      { method: 'POST' },
    );
    if (!response.ok) {
      const payload = await response.json().catch(() => null) as { message?: string } | null;
      throw new Error(payload?.message || t('Could not record the decision ({status}).', { status: response.status }));
    }
  };

  return (
    <RunTraceView
      runId={runId}
      onBack={() => navigate('/runs')}
      onOpenRun={(nextRunId) => navigate(`/runs/${encodeURIComponent(nextRunId)}`)}
      onDecideApproval={decideApproval}
    />
  );
}

function RunHistoryScreen({ navigate }: FrontendScreenProps) {
  const { profile } = useAuth();
  const canReadAll = hasPermission([...(profile?.permissions ?? [])], RUNS_READ_ALL_PERMISSION);
  // Who may read every run opens on everyone's; "Mine" is chosen and kept in the address.
  const [mine, setMine] = useState(() => new URLSearchParams(window.location.search).get('scope') === 'own');
  return (
    <RunHistoryPage
      scope={canReadAll && !mine ? 'all' : 'own'}
      onScopeChange={canReadAll ? (scope) => { setMine(scope === 'own'); navigate(scope === 'all' ? '/admin/runs' : '/runs?scope=own'); } : undefined}
      onOpenRun={(runId) => navigate(`/runs/${encodeURIComponent(runId)}`)}
      onOpenSession={(sessionId) => navigate(`/chat/${encodeURIComponent(sessionId)}`)}
    />
  );
}

/** Everyone's runs: the same screen as the person's own, for who holds the permission. */
function AllRunsScreen({ navigate }: FrontendScreenProps) {
  return (
    <RunHistoryPage
      scope="all"
      onScopeChange={(scope) => navigate(scope === 'all' ? '/admin/runs' : '/runs?scope=own')}
      onOpenRun={(runId) => navigate(`/runs/${encodeURIComponent(runId)}`)}
      onOpenSession={(sessionId) => navigate(`/chat/${encodeURIComponent(sessionId)}`)}
    />
  );
}

function ApprovalsScreen({ navigate }: FrontendScreenProps) {
  const newChatPath = useNewChatPath();
  return (
    <ApprovalsPage
      onOpenRun={(runId) => navigate(`/runs/${encodeURIComponent(runId)}`)}
      onOpenChat={(sessionId) => navigate(sessionId ? `/chat/${encodeURIComponent(sessionId)}` : newChatPath)}
    />
  );
}

function PlanListScreen({ navigate }: FrontendScreenProps) {
  return <PlanListPage onOpenPlan={(planId) => navigate(`/plans/${encodeURIComponent(planId)}`)} />;
}

function PlanDetailScreen({ navigate, params }: FrontendScreenProps) {
  if (!params.planId) return null;
  return (
    <PlanDetailPage
      key={params.planId}
      planId={params.planId}
      onBack={() => navigate('/plans')}
      onOpenRun={(runId) => navigate(`/runs/${encodeURIComponent(runId)}`)}
    />
  );
}

// The layout watches the plans and redraws the menu when this changes.
const canReadPlans = (context: { roles: readonly string[]; permissions: readonly string[] }) =>
  holdsPermission(context.roles, context.permissions, PERMISSIONS.plansRead);

// A person who only reads and chats has no Alexa settings; the server refuses the same.
const canUseAlexa = (context: Parameters<typeof canReadPlans>[0]) =>
  holdsPermission(context.roles, context.permissions, 'lari.tools.execute')
  || holdsPermission(context.roles, context.permissions, PERMISSIONS.channelsManage);

// The menu offers Alexa to who sets the channel up, and to anyone else only where voice linking is on.
const listsAlexa = (context: FrontendContext) => canUseAlexa(context)
  && (holdsPermission(context.roles, context.permissions, PERMISSIONS.channelsManage) || context.featureFlags?.[VOICE_LINKING_FLAG] === true);

export const coreFrontendModule: LariFrontendModule = {
  id: 'core',
  version: '1.0.0',
  label: msg('Core workspace'),
  // The group is declared by the administration module too (the registry requires identical values): Run history
  // belongs to Knowledge & AI for every user, and must keep its name when administration is not active.
  navigationGroups: [{ id: 'knowledge-ai', label: msg('Knowledge & AI'), order: 60 }],
  routes: [
    { id: 'workspace-chat', path: '/', screen: ChatScreen, title: msg('Chat') },
    // The chat when the host names another landing route: the root address then belongs to that route.
    { id: 'workspace-chat-new', path: '/chat', screen: ChatScreen, title: msg('Chat') },
    { id: 'workspace-chat-session', path: '/chat/:sessionId', screen: ChatScreen, title: msg('Chat') },
    { id: 'run-history', path: '/runs', screen: RunHistoryScreen, layout: 'page', title: msg('Run history') },
    // The API refuses an Administrator without the permission itself, so the role alone is not enough here either.
    {
      id: 'admin-runs', path: '/admin/runs', screen: AllRunsScreen, layout: 'page', navigationRouteId: 'run-history', title: msg('Run history'),
      visibleWhen: (context) => hasPermission([...context.permissions], RUNS_READ_ALL_PERMISSION),
    },
    { id: 'approvals', path: '/approvals', screen: ApprovalsScreen, layout: 'page' },
    { id: 'plans', path: '/plans', screen: PlanListScreen, layout: 'page', title: msg('Plans'), visibleWhen: canReadPlans },
    { id: 'plan', path: '/plans/:planId', screen: PlanDetailScreen, layout: 'page', navigationRouteId: 'plans', title: msg('Plan'), visibleWhen: canReadPlans },
    // Open to every signed-in user (no permission) and reached from the account menu, so it has no navigation entry.
    { id: 'preferences', path: '/preferences', screen: PreferencesScreen, layout: 'page', title: msg('Preferences') },
    { id: 'alexa', path: '/alexa', screen: AlexaScreen, layout: 'page', title: msg('Alexa'), visibleWhen: canUseAlexa },
    { id: 'run-trace', path: '/runs/:runId', screen: RunTraceScreen, layout: 'page', navigationRouteId: 'run-history', title: msg('Run trace') },
  ],
  navigation: [
    // The way from any screen back to the conversation; /chat exists whatever route the host lands on.
    { id: 'chat-nav', label: msg('Chat'), group: 'knowledge-ai', routeId: 'workspace-chat-new', order: 14, icon: 'send' },
    {
      id: 'run-history-nav',
      label: msg('Run history'),
      group: 'knowledge-ai',
      routeId: 'run-history',
      order: 15,
      icon: 'play',
    },
    { id: 'plans-nav', label: msg('Plans'), group: 'knowledge-ai', routeId: 'plans', order: 17, icon: 'build', visibleWhen: canReadPlans, badge: () => planAttentionCount() },
    { id: 'alexa-nav', label: msg('Alexa'), group: 'knowledge-ai', routeId: 'alexa', order: 18, icon: 'bell', visibleWhen: listsAlexa },
    { id: 'approvals-nav', label: msg('Approvals'), group: 'knowledge-ai', routeId: 'approvals', order: 16, icon: 'check' },
  ],
};
