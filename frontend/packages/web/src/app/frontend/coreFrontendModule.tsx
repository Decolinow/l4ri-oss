import React from 'react';
import LariChat from '../../pages/ChatPage/LariChat';
import { RunTraceView } from '../../features/trace/RunTraceView';
import { RunHistoryPage } from '../../features/trace/RunHistoryPage';
import { ApprovalsPage } from '../../features/approvals/ApprovalsPage';
import { PreferencesPage } from '../../features/preferences/PreferencesPage';
import { canAccessAdmin, hasPermission, RUNS_READ_ALL_PERMISSION } from '../../features/admin/accessControl';
import { useAuth } from '../AuthContext';
import { useFrontendHost } from './frontendHostContext';
import type { FrontendScreenProps, LariFrontendModule } from './frontendContracts';

/**
 * The address of a new conversation. The root address opens the chat unless the host names a landing route, and then the
 * root is that route, so a new conversation lives at `/chat`.
 */
function useNewChatPath(): string {
  return useFrontendHost().homePath ? '/chat' : '/';
}

function ChatScreen({ navigate, params }: FrontendScreenProps) {
  const { profile } = useAuth();
  const newChatPath = useNewChatPath();
  const canOpenAdmin = canAccessAdmin(profile?.roles, profile?.permissions);

  return (
    <LariChat
      onOpenAdmin={canOpenAdmin ? () => navigate('/admin') : undefined}
      onOpenPreferences={() => navigate('/preferences')}
      initialSessionId={params.sessionId}
      onSessionChange={(sessionId, options) => navigate(sessionId ? `/chat/${encodeURIComponent(sessionId)}` : newChatPath, options)}
      onOpenRun={(runId) => navigate(`/runs/${encodeURIComponent(runId)}`)}
    />
  );
}

function PreferencesScreen() {
  return <PreferencesPage />;
}

function RunTraceScreen({ navigate, params }: FrontendScreenProps) {
  const { apiFetch } = useAuth();
  const runId = params.runId;
  if (!runId) return null;

  const decideApproval = async (targetRunId: string, toolCallId: string, approved: boolean) => {
    const action = approved ? 'approve' : 'reject';
    const response = await apiFetch(
      `/api/lari/runs/${encodeURIComponent(targetRunId)}/approvals/${encodeURIComponent(toolCallId)}/${action}`,
      { method: 'POST' },
    );
    if (!response.ok) {
      const payload = await response.json().catch(() => null) as { message?: string } | null;
      throw new Error(payload?.message || `Could not record the decision (${response.status}).`);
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
  return (
    <RunHistoryPage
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

export const coreFrontendModule: LariFrontendModule = {
  id: 'core',
  version: '1.0.0',
  label: 'Core workspace',
  // The group is declared by the administration module too (the registry requires identical values): Agent Runs
  // belongs to Knowledge & AI for every user, and must keep its name when administration is not active.
  navigationGroups: [{ id: 'knowledge-ai', label: 'Knowledge & AI', order: 60 }],
  routes: [
    { id: 'workspace-chat', path: '/', screen: ChatScreen },
    // The chat when the host names another landing route: the root address then belongs to that route.
    { id: 'workspace-chat-new', path: '/chat', screen: ChatScreen },
    { id: 'workspace-chat-session', path: '/chat/:sessionId', screen: ChatScreen },
    { id: 'run-history', path: '/runs', screen: RunHistoryScreen, layout: 'page' },
    { id: 'approvals', path: '/approvals', screen: ApprovalsScreen, layout: 'page' },
    // Open to every signed-in user (no permission) and reached from the account menu, so it has no navigation entry.
    { id: 'preferences', path: '/preferences', screen: PreferencesScreen, layout: 'page' },
    { id: 'run-trace', path: '/runs/:runId', screen: RunTraceScreen, layout: 'page', navigationRouteId: 'run-history' },
  ],
  navigation: [
    {
      id: 'run-history-nav',
      label: 'Agent Runs',
      group: 'knowledge-ai',
      routeId: 'run-history',
      order: 15,
      icon: 'play',
      // An administrator who can read every run finds them under Administration, Governance, Runs (the all-users history
      // includes their own): one entry, not two. Everybody else keeps this entry for their own runs.
      visibleWhen: (context) => !(
        context.roles.some((role) => role.trim().toLowerCase() === 'administrator')
        && hasPermission([...context.permissions], RUNS_READ_ALL_PERMISSION)
      ),
    },
    { id: 'approvals-nav', label: 'Approvals', group: 'knowledge-ai', routeId: 'approvals', order: 16, icon: 'check' },
  ],
};
