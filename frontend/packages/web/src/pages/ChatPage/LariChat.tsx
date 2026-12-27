import React, { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useStableCallback } from '../../hooks/useStableCallback';
import type { LariChatOptions } from '../../app/frontend/frontendContracts';
import { ArrowLeft, AudioLines, Compass, FileText, Home, Lightbulb, Loader2, ShieldCheck, Sparkles, Workflow, History } from 'lucide-react';
import logo from '../../assets/logo.svg';
import logoLight from '../../assets/logo-light.svg';
import { useOptionalLariTheme } from '../../design-system/theme/LariThemeProvider';
import { AgentRunEventType, ChatAgent, ChatMessage, ChatSession } from '../../types';
import { useLari } from '../../hooks/useLari';
import { findPendingQuestions } from '../../features/chat/userQuestions';
import { useAuth } from '../../app/AuthContext';
import { permissionLabel } from '../../features/admin/accessControl';
import { holdsPermission, PERMISSIONS } from '../../features/admin/adminPermissions';
import { useLariConfirm } from '../../design-system/hooks';
import { LariAlert, LariEmptyState, LariLoader } from '../../design-system/components';
import { UserMenu } from '../../app/UserMenu';
import { useFrontendHost } from '../../app/frontend/frontendHostContext';
import { useUserPreferences, type ChatDisplayMode } from '../../app/preferences/userPreferences';
import { ConnectionIndicator } from '../../features/chat/ConnectionIndicator';
import { useFormatters } from '../../hooks/useFormatters';
import { messageContainsRunEvent, reduceRunEvent } from '../../features/chat/runEventReducer';
import { RawHistoryMessage, reconstructHistory } from '../../features/chat/reconstructHistory';
import { MediaJobProgressCard } from '../../features/chat/media';
import { useSessionChannel } from '../../hooks/useSessionChannel';
import { useChatAttachments } from '../../features/chat/useChatAttachments';
import { useBackgroundJobPolling } from '../../features/chat/useBackgroundJobPolling';
import { parseStartedRun, StartedRun } from '../../features/chat/media/jobProgress';
import { ChatHeaderMenu } from '../../features/chat/ChatHeaderMenu';
import { useConversationMemory } from '../../features/chat/useConversationMemory';
import { RenameConversationDialog } from '../../features/chat/RenameConversationDialog';
import { parseChatLimits, LONG_INPUT_FILE_CHARACTERS } from '../../features/chat/longInput';
import { useCountdown } from '../../hooks/useCountdown';
import { Button, Select } from 'antd';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { PendingDecisionChip } from '../../features/chat/PendingDecisionChip';
import { ChatComposer } from '../../features/chat/ChatComposer';
import { SpendNotice } from '../../features/chat/SpendNotice';
import { findAdjustableApproval, MAX_ADJUSTMENT_CHARACTERS } from '../../features/chat/pendingAdjustment';
import { useSpeechPlayer } from '../../features/chat/voice/useSpeechPlayer';
import { useVoiceSetup } from '../../features/chat/voice/useVoiceSetup';
import { VoiceContext } from '../../features/chat/voice/VoiceContext';
import { useVoiceMessage, VoiceConsentModal, VoiceDraftPanel } from '../../features/chat/voice/VoiceMessageControls';
import type { VoiceNote } from '../../features/chat/voice/voiceClient';
import { ConversationStrip } from '../../features/chat/voice/conversation/ConversationStrip';
import { useVoiceConversation } from '../../features/chat/voice/conversation/useVoiceConversation';
import { guardrailChatText } from '../../utils/guardrailMessage';
import { subscribeComposerPrefill } from '../../features/chat/composerPrefill';
import { ChatMessageItem } from '../../features/chat/ChatMessageItem';
import { ConversationSidebar } from '../../features/chat/ConversationSidebar';
import { useChatRunActions, type EditedMessage } from '../../features/chat/useChatRunActions';
import { useChatSessions } from '../../features/chat/useChatSessions';
import { agentDisplayName } from '../../utils/agentName';
import { t, msg, getLanguage } from '../../i18n';

/** Each suggestion has its own icon, so the three cards read as three different starting points. */
const suggestionIcons = [Compass, ShieldCheck, Workflow, FileText, Lightbulb];
const defaultSuggestions = [
  {
    Icon: Compass,
    title: msg('Explore the framework'),
    description: msg('Explain the Lari.AI architecture and its main components.'),
  },
  {
    Icon: ShieldCheck,
    title: msg('Review an implementation'),
    description: msg('Analyze this code and suggest quality and security improvements.'),
  },
  {
    Icon: Workflow,
    title: msg('Plan an automation'),
    description: msg('Create a plan to automate this workflow using agents and tools.'),
  },
];

/** The events after which a run followed from here has nothing more to say. */
const RUN_ENDED = new Set<AgentRunEventType>([
  AgentRunEventType.RunCompleted,
  AgentRunEventType.RunFailed,
  AgentRunEventType.RunCancelled,
  AgentRunEventType.BudgetExceeded,
  AgentRunEventType.ContextLimitExceeded,
]);

/** The picker value of the agent a conversation has been with: the agent's id, or `automatic` for the default agent or none. */
export const resolveSessionAgentOption = (session: ChatSession | undefined, agents: ChatAgent[]): string => {
  if (!session) return 'automatic';
  const sessionAgentId = typeof session.defaultAgentId === 'string'
    ? session.defaultAgentId
    : session.defaultAgentId?.value;
  if (!sessionAgentId && !session.agentName) return 'automatic';
  const sessionAgent = (sessionAgentId ? agents.find((agent) => agent.id === sessionAgentId) : undefined)
    ?? agents.find((agent) => agent.name.localeCompare(session.agentName || '', undefined, { sensitivity: 'accent' }) === 0);
  return sessionAgent?.isDefault ? 'automatic' : sessionAgent?.id || 'automatic';
};

/**
 * The label of the "Automatic" choice of the agent selector: the default agent and, when the host reports it, the provider and
 * model it uses for this tenant ("Automatic — DefaultAgent (OpenRouter · model)"), or that none is configured yet.
 */
export const describeAutomaticAgent = (agent: ChatAgent | undefined): string => {
  if (!agent) return t('Automatic');
  const resolved = agent.resolvedProvider;
  const name = agentDisplayName(agent.name);
  if (!resolved) return `${t('Automatic')} — ${name}`;
  if (resolved.source === 'none') return `${t('Automatic')} — ${name} (${t('no model provider configured')})`;
  const provider = resolved.displayName || resolved.provider || '';
  const detail = [provider, resolved.model].filter(Boolean).join(' · ');
  return detail ? `${t('Automatic')} — ${name} (${detail})` : `${t('Automatic')} — ${name}`;
};

/** After a run ends, the history is polled this long (while the session channel is not live) in case a job it started delivers a result. */
const PUBLISHED_RESULT_POLL_WINDOW_MS = 10 * 60 * 1000;
/** The cursor of the page before the one the response holds, or null when the response says nothing older exists. */
const readOlderCursor = (response: Response): string | null =>
  response.headers?.get?.('X-Lari-Has-More') === 'true' ? response.headers.get('X-Lari-Next-Before') : null;

const scrollMessagesToBottom = (element: HTMLDivElement, behavior: ScrollBehavior) => {
  if (typeof element.scrollTo === 'function') {
    element.scrollTo({ top: element.scrollHeight, behavior });
  } else {
    // JSDOM does not implement Element.scrollTo. The fallback also remains
    // safe for older embedded browsers without the smooth-scroll API.
    element.scrollTop = element.scrollHeight;
  }
};

export default function LariChat({
  onOpenAdmin,
  onOpenPreferences,
  onOpenRun,
  onOpenPlan,
  initialSessionId,
  onSessionChange,
  getRunHeaders,
  onCancelMediaJob,
  returnLink,
  onOpenHome,
  onOpenSpendCeiling,
  suggestions: hostSuggestions,
  contextLabel,
  isAutomaticTest,
  agentChoice = 'composer',
}: {
  /** Where the agent choice sits (see `LariChatOptions.agentChoice`). */
  agentChoice?: LariChatOptions['agentChoice'];
  /** The host's starting points (see `LariChatOptions.suggestions`). */
  suggestions?: LariChatOptions['suggestions'];
  /** What the assistant is working for, shown on a new conversation (see `LariChatOptions.getContextLabel`). */
  contextLabel?: string;
  /** See `LariChatOptions.isAutomaticTest`. */
  isAutomaticTest?: LariChatOptions['isAutomaticTest'];
  /** Present only when the user may open administration; it appears in the account menu. */
  onOpenAdmin?: () => void;
  /** Opens the Preferences screen from the account menu. */
  onOpenPreferences?: () => void;
  onOpenRun?: (runId: string) => void;
  onOpenPlan?: (planId: string) => void;
  /** A link above the title that leads back to the screen the conversation was opened from (the approvals inbox). */
  returnLink?: { label: string; onClick: () => void };
  /**
   * Present when the host names a landing route: the header keeps a link to it (a `returnLink` takes its place) and the
   * account menu an entry.
   */
  onOpenHome?: () => void;
  /** Opens where the brand's spending ceiling is changed; a reached ceiling then offers it in place of trying again. */
  onOpenSpendCeiling?: () => void;
  /** Extra headers for the request that starts a run (see `LariChatOptions.getRunHeaders`). */
  getRunHeaders?: LariChatOptions['getRunHeaders'];
  /** Cancels a long job of the open conversation (see `LariChatOptions.onCancelMediaJob`). */
  onCancelMediaJob?: LariChatOptions['onCancelMediaJob'];
  /**
   * The conversation the address names (`/chat/<id>`). The chat opens it when the chat mounts and whenever it changes (Back and
   * Forward included); without it the chat is on a new conversation.
   */
  initialSessionId?: string;
  /**
   * Called when the chat wants the address to name another conversation (`null` is the new-conversation address): a conversation was
   * opened or started. `replace` is set when the address only records where the chat already is. Without it the chat does not touch
   * the address and opens conversations directly.
   */
  onSessionChange?: (sessionId: string | null, options?: { replace?: boolean }) => void;
}) {
  const [currentSessionId, setCurrentSessionId] = useState<string | null>(null);
  const [messages, setMessages] = useState<ChatMessage[]>([]);
  const [isHistoryLoading, setIsHistoryLoading] = useState(false);
  const [historyError, setHistoryError] = useState<string | null>(null);
  // The address named a conversation that does not exist (or is another person's): the chat says so instead of an error to retry.
  const [isSessionNotFound, setIsSessionNotFound] = useState(false);
  const renameReturnRef = useRef<HTMLElement | null>(null);
  const [renameTarget, setRenameTarget] = useState<{ id: string; name: string } | null>(null);
  const [input, setInput] = useState('');
  // A text another screen asked to have written here (see prefillChatComposer); what is already being written is kept.
  useEffect(() => subscribeComposerPrefill((text) => {
    setInput((current) => (current.trim() ? current : text));
    window.setTimeout(() => document.getElementById('composer-input')?.focus(), 0);
  }), []);
  // The host's own inline limit, learned from the create-run response; until then the default it ships with.
  const [inlineThreshold, setInlineThreshold] = useState(LONG_INPUT_FILE_CHARACTERS);
  // The absolute limit of a message, learned from the host before the first send; unknown (no check) until then.
  const [maxInputCharacters, setMaxInputCharacters] = useState<number | null>(null);
  const [isSidebarOpen, setIsSidebarOpen] = useState(false);
  const [preferences, updatePreferences] = useUserPreferences();
  const chatDisplayMode = preferences.chatDisplayMode;
  const [showScrollToLatest, setShowScrollToLatest] = useState(false);
  const [chatAgents, setChatAgents] = useState<ChatAgent[]>([]);
  const [selectedAgentId, setSelectedAgentId] = useState<string>('automatic');
  const selectableChatAgents = chatAgents.filter((agent) => !agent.isDefault);
  // The agent a conversation ran its latest message with, when that was not the agent it started with (the stored conversation keeps
  // the starting agent), so a switch is noticed once and not again after the message is sent.
  const [agentUsedBySession, setAgentUsedBySession] = useState<Record<string, string>>({});
  const agentUsedBySessionRef = useRef(agentUsedBySession);
  agentUsedBySessionRef.current = agentUsedBySession;
  const { profile, accessToken, apiFetch, expireSession } = useAuth();
  // Starting a run needs "Run agents". A profile that carries neither roles nor permissions says nothing, so it is not restricted.
  const canRun = !profile || (!profile.roles?.length && !profile.permissions?.length)
    || holdsPermission(profile.roles, profile.permissions, PERMISSIONS.runsExecute);
  const homeLabel = useFrontendHost().navigation?.homeLabel ?? t('Back to home');
  const { formatTime } = useFormatters();
  const {
    isRunning,
    isCancelling,
    error,
    connectionStatus,
    runsThrottledUntil,
    startRun,
    approveTool,
    respondToQuestion,
    followRun,
    cancelRun,
    resetRunState,
    reconnect,
  } = useLari(accessToken, undefined, { onUnauthorized: expireSession, getRunHeaders });
  const {
    sessions, setSessions, sessionsNextOffset, showArchived, setShowArchived, isSessionsLoading, isLoadingMoreSessions,
    sessionQuery, setSessionQuery, sessionError, setSessionError, loadMoreSessions, fetchSessions, renameSession,
    discardSessionsRequest,
  } = useChatSessions(apiFetch, profile?.tenantId);
  const conversationMemory = useConversationMemory(apiFetch, currentSessionId);
  // The agent the open conversation has been with, as a picker value.
  const conversationAgentId = currentSessionId
    ? agentUsedBySession[currentSessionId]
      ?? resolveSessionAgentOption(sessions.find((candidate) => candidate.id === currentSessionId), chatAgents)
    : 'automatic';

  // A host module can publish a result (a finished video) into the open conversation, outside any run. The channel delivers it and the
  // progress of its job; while it is not live and a run just ended, the history is polled for a few minutes instead.
  const [lastRunEndedAt, setLastRunEndedAt] = useState<number | null>(null);
  const wasRunningRef = useRef(false);
  useEffect(() => {
    if (wasRunningRef.current && !isRunning) setLastRunEndedAt(Date.now());
    wasRunningRef.current = isRunning;
  }, [isRunning]);
  const appendPublishedMessage = useCallback((raw: RawHistoryMessage) => {
    setMessages((current) => (current.some((message) => message.id === raw.id)
      ? current
      : [...current, ...reconstructHistory([raw], [])]));
  }, []);
  const runStartedElsewhereRef = useRef<(run: StartedRun) => void>(() => undefined);
  const sessionChannel = useSessionChannel({
    onRunStarted: (run) => runStartedElsewhereRef.current(run),
    sessionId: currentSessionId,
    accessToken,
    apiFetch,
    onMessage: appendPublishedMessage,
    pollUntil: lastRunEndedAt === null ? null : lastRunEndedAt + PUBLISHED_RESULT_POLL_WINDOW_MS,
  });
  const themeMode = useOptionalLariTheme()?.mode ?? 'light';
  const throttledSecondsRemaining = useCountdown(runsThrottledUntil);
  const isThrottled = throttledSecondsRemaining !== null;
  const { confirm } = useLariConfirm();
  const hasPendingApproval = messages.some((message) =>
    message.role === 'assistant'
    && message.toolCalls?.some((tool) => tool.status === 'pending_approval')
  );
  // A run that waits for an answer does not hold the composer: a new message dismisses the question.
  const pendingQuestions = findPendingQuestions(messages);
  const hasPendingQuestion = pendingQuestions.length > 0;
  const isChatBusy = (isRunning && !hasPendingQuestion) || hasPendingApproval;
  const isAdjusting = !hasPendingQuestion && findAdjustableApproval(messages) !== null;
  const pendingApprovals = messages.reduce((count, message) => count + (message.toolCalls ?? []).filter((tool) => tool.status === 'pending_approval').length, 0);
  const decideFirst = pendingApprovals > 0 && !hasPendingQuestion ? t('Decide the request above or write the change') : undefined;
  const attachmentState = useChatAttachments(apiFetch, isChatBusy);
  const {
    attachments, setAttachments, images, setImages, setImageUpload, setUploadError, setUploadThrottledUntil,
  } = attachmentState;
  // Once the person is writing their own message the starter cards step aside: a growing composer never covers them. A card that
  // was just chosen keeps the grid, so the person can still pick another one.
  const suggestions = hostSuggestions?.length
    ? hostSuggestions.map((item, index) => ({ Icon: suggestionIcons[index % suggestionIcons.length], title: item.title, description: item.prompt }))
    : defaultSuggestions;
  const showSuggestions = input.trim() === '' || suggestions.some((suggestion) => suggestion.description === input);
  const scrollRef = useRef<HTMLDivElement>(null);
  const shouldFollowMessagesRef = useRef(true);
  // A conversation that was just opened jumps to its end: a smooth scroll is read as the person scrolling up half way through.
  const jumpToEndRef = useRef(false);
  const activeAssistantIdRef = useRef<string | null>(null);
  const previousTenantIdRef = useRef<string | undefined>(profile?.tenantId);
  const historyRequestRef = useRef<AbortController | null>(null);
  const historyRequestIdRef = useRef(0);
  // Older messages than the page on screen: the cursor of the next older page (null when there are none) and the pages already loaded.
  const [olderCursor, setOlderCursor] = useState<string | null>(null);
  const [isLoadingOlder, setIsLoadingOlder] = useState(false);
  const olderMessagesRef = useRef<ChatMessage[]>([]);
  // The address is the source of truth for which conversation is open. These refs let the effects below read the latest values
  // without running again when they change.
  const routeSessionId = initialSessionId ?? null;
  const routeSessionIdRef = useRef(routeSessionId);
  routeSessionIdRef.current = routeSessionId;
  const currentSessionIdRef = useRef<string | null>(null);
  currentSessionIdRef.current = currentSessionId;
  const isChatBusyRef = useRef(false);
  isChatBusyRef.current = isChatBusy;
  const onSessionChangeRef = useRef(onSessionChange);
  onSessionChangeRef.current = onSessionChange;
  const isSessionNotFoundRef = useRef(false);
  isSessionNotFoundRef.current = isSessionNotFound;
  // Leaving the open conversation ends the voice conversation.
  const stopConversationRef = useRef<() => void>(() => undefined);

  const selectChatDisplayMode = (mode: ChatDisplayMode) => updatePreferences({ chatDisplayMode: mode });

  const handleRunEvent = useCallback((event: Parameters<typeof reduceRunEvent>[1]) => {
    setMessages((current) => {
      const messageIndex = current.findIndex((message) => messageContainsRunEvent(message, event));
      if (messageIndex < 0) return current;

      const next = [...current];
      next[messageIndex] = reduceRunEvent(next[messageIndex], event);
      return next;
    });
  }, []);
  useBackgroundJobPolling(messages, apiFetch, handleRunEvent);

  // The run this screen follows without having started it: found after a reload, or announced for another screen.
  const followedRunRef = useRef<string | null>(null);
  // False while a conversation's history is still being put on screen, which would replace what is attached to it.
  const historySettledRef = useRef(true);
  const sendCountRef = useRef(0);
  const messagesRef = useRef(messages);
  messagesRef.current = messages;
  const isRunningRef = useRef(isRunning);
  isRunningRef.current = isRunning;

  // Loads the page of messages before the oldest one on screen and puts it above, keeping what the person is reading in place.
  const loadOlderMessages = async () => {
    const sessionId = currentSessionIdRef.current;
    if (!sessionId || !olderCursor || isLoadingOlder) return;
    setIsLoadingOlder(true);
    try {
      const response = await apiFetch(`/api/lari/Sessions/${sessionId}/history?limit=50&before=${encodeURIComponent(olderCursor)}`);
      if (!response.ok) throw new Error(`History request failed with status ${response.status}`);
      const raw: RawHistoryMessage[] = await response.json();
      if (currentSessionIdRef.current !== sessionId) return;
      const older = reconstructHistory(raw, []);
      const scroller = scrollRef.current;
      const heightBefore = scroller?.scrollHeight ?? 0;
      olderMessagesRef.current = [...older, ...olderMessagesRef.current];
      setMessages((current) => [...older, ...current]);
      setOlderCursor(readOlderCursor(response));
      requestAnimationFrame(() => {
        if (scroller) scroller.scrollTop += scroller.scrollHeight - heightBefore;
      });
    } catch (olderError) {
      console.error('Error loading older messages', olderError);
      setHistoryError(t('Could not load older messages. Please try again.'));
    } finally {
      setIsLoadingOlder(false);
    }
  };

  // Reads the conversation again without clearing the screen, to show what the server saved for a run followed from here.
  const reloadHistory = async (sessionId: string) => {
    const sends = sendCountRef.current;
    try {
      const [historyResponse, eventsResponse] = await Promise.all([
        apiFetch(`/api/lari/Sessions/${sessionId}/history`),
        apiFetch(`/api/lari/Sessions/${sessionId}/history/events`),
      ]);
      if (!historyResponse.ok) return;
      const raw: RawHistoryMessage[] = await historyResponse.json();
      const events = eventsResponse.ok ? await eventsResponse.json() : [];
      // A message sent meanwhile is newer than what was read.
      if (currentSessionIdRef.current !== sessionId || sendCountRef.current !== sends) return;
      const reconstructed = reconstructHistory(raw, events);
      setMessages([...olderMessagesRef.current, ...reconstructed]);
      sessionChannel.advanceCursor(Math.max(0, ...raw.map((message) => message.sequence ?? 0)));
      activeAssistantIdRef.current = reconstructed.find((message) => message.role === 'assistant'
        && message.toolCalls?.some((tool) => tool.status === 'pending_approval'))?.id ?? activeAssistantIdRef.current;
    } catch (reloadError) {
      console.error(reloadError);
    }
  };

  const followActiveRun = (sessionId: string, run: StartedRun) => {
    if (followedRunRef.current === run.runId) return;
    followedRunRef.current = run.runId;
    const assistantId = `run-${run.runId}`;
    activeAssistantIdRef.current = assistantId;
    setMessages((current) => {
      const asked = current.some((message) => message.role === 'user' && message.runId === run.runId);
      return [
        ...current.filter((message) => !(message.role === 'assistant' && message.runId === run.runId)),
        ...(asked || !run.input ? [] : [{
          id: `${assistantId}-input`, role: 'user' as const, content: run.input, runId: run.runId, createdAt: new Date().toISOString(),
        }]),
        { id: assistantId, role: 'assistant' as const, content: '', runId: run.runId, toolCalls: [], timeline: [] },
      ];
    });
    void followRun?.(run.runId, (event) => {
      handleRunEvent(event);
      if (event.runId === run.runId && !event.sourceRunId && RUN_ENDED.has(event.type)) {
        followedRunRef.current = null;
        void reloadHistory(sessionId);
      }
    });
  };

  // Asks the host which run is answering the conversation, and follows it. `known` skips the idle check for a caller that has
  // just been told the conversation is busy.
  const syncActiveRun = async (sessionId: string, known = false) => {
    try {
      const response = await apiFetch(`/api/lari/Sessions/${sessionId}/active-run`);
      const run = response.ok && response.status !== 204 ? parseStartedRun(await response.json()) : null;
      if (currentSessionIdRef.current !== sessionId || (!known && isRunningRef.current)) return;
      if (run) followActiveRun(sessionId, run);
      // Nothing is running any more, so whatever was in the way is in the history now (an approval to decide, an answer).
      else if (known) void reloadHistory(sessionId);
    } catch (syncError) {
      console.error(syncError);
    }
  };

  runStartedElsewhereRef.current = (run) => {
    const sessionId = currentSessionIdRef.current;
    if (!sessionId || !historySettledRef.current || isChatBusyRef.current || isRunningRef.current
      || messagesRef.current.some((message) => message.runId === run.runId)) return;
    followActiveRun(sessionId, run);
  };

  // The channel announces a run only while it is connected: whatever started before that is asked for here.
  useEffect(() => {
    if (sessionChannel.status !== 'live' || !currentSessionId) return;
    if (historySettledRef.current && !isChatBusyRef.current && !isRunningRef.current) void syncActiveRun(currentSessionId);
    // syncActiveRun is recreated on every render; only the channel and the conversation matter here.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [sessionChannel.status, currentSessionId]);

  useEffect(() => {
    const tenantChanged = Boolean(
      previousTenantIdRef.current
      && profile?.tenantId
      && previousTenantIdRef.current !== profile.tenantId
    );

    if (tenantChanged) {
      discardSessionsRequest();
      historyRequestRef.current?.abort();
      historyRequestIdRef.current += 1;
      resetRunState();
      setCurrentSessionId(null);
      setMessages([]);
      setIsHistoryLoading(false);
      setHistoryError(null);
      setSelectedAgentId('automatic');
      setInput('');
      setAttachments([]);
      setImages([]);
      setUploadError(null);
      setSessionError(null);
      setIsSessionNotFound(false);
      setRenameTarget(null);
      setIsSidebarOpen(false);
      setUploadThrottledUntil(null);
      onSessionChangeRef.current?.(null, { replace: true });
    }

    previousTenantIdRef.current = profile?.tenantId;
  }, [profile?.tenantId, resetRunState, discardSessionsRequest]);

  // The host's message limits, so the composer can warn before the first send. Best effort: without them the defaults stay.
  useEffect(() => {
    let cancelled = false;
    apiFetch('/api/lari/chat/limits')
      .then(async (response) => response.ok ? parseChatLimits(await response.json()) : null)
      .then((limits) => {
        if (cancelled || !limits) return;
        setInlineThreshold(limits.inlineInputCharacters);
        setMaxInputCharacters(limits.maxInputCharacters);
        setImageUpload(limits.imageUpload);
      })
      .catch(() => undefined);
    return () => { cancelled = true; };
  }, [apiFetch, profile?.tenantId]);

  useEffect(() => {
    let cancelled = false;
    apiFetch('/api/lari/agents')
      .then(async (response) => response.ok ? response.json() : [])
      .then((agents: ChatAgent[]) => { if (!cancelled) setChatAgents(agents); })
      .catch(() => undefined);
    return () => { cancelled = true; };
  }, [apiFetch, profile?.tenantId]);

  useEffect(() => {
    if (!currentSessionId) return;

    const session = sessions.find((candidate) => candidate.id === currentSessionId);
    if (!session) {
      setSelectedAgentId('automatic');
      return;
    }

    setSelectedAgentId(agentUsedBySessionRef.current[currentSessionId] ?? resolveSessionAgentOption(session, chatAgents));
  }, [chatAgents, currentSessionId, sessions]);

  const handleMessagesScroll = useCallback(() => {
    const element = scrollRef.current;
    if (!element) return;

    const distanceFromBottom = element.scrollHeight - element.scrollTop - element.clientHeight;
    const shouldFollow = distanceFromBottom < 96;
    shouldFollowMessagesRef.current = shouldFollow;
    setShowScrollToLatest(!shouldFollow && messages.length > 0);
  }, [messages.length]);

  const scrollToLatest = useCallback(() => {
    const element = scrollRef.current;
    if (!element) return;

    shouldFollowMessagesRef.current = true;
    setShowScrollToLatest(false);
    scrollMessagesToBottom(element, 'smooth');
  }, []);

  useEffect(() => {
    const element = scrollRef.current;
    if (!element || !shouldFollowMessagesRef.current) return;
    // A new conversation is read from its title: going to the end would open it with the greeting cut off.
    if (messages.length === 0) {
      element.scrollTop = 0;
      return;
    }

    // Avoid a visible animation on every streamed token. New settled
    // messages still use the smooth behavior from the CSS scroll context.
    scrollMessagesToBottom(element, isRunning || jumpToEndRef.current ? 'auto' : 'smooth');
  }, [messages, isRunning]);

  // A picture takes its height when it loads, after the scroll to the end: the end is followed again.
  const followLoadedMedia = useCallback(() => {
    const element = scrollRef.current;
    if (element && shouldFollowMessagesRef.current && !element.querySelector('.welcome')) scrollMessagesToBottom(element, 'auto');
  }, []);

  // Puts the chat on an empty new conversation. It does not touch the address: the callers that start one do that.
  const resetConversation = () => {
    stopConversationRef.current();
    if (hasPendingQuestion) resetRunState();
    historyRequestRef.current?.abort();
    historyRequestRef.current = null;
    historyRequestIdRef.current += 1;
    historySettledRef.current = true;
    followedRunRef.current = null;
    shouldFollowMessagesRef.current = true;
    setShowScrollToLatest(false);
    setCurrentSessionId(null);
    setSelectedAgentId('automatic');
    setMessages([]);
    setIsHistoryLoading(false);
    setHistoryError(null);
    setIsSessionNotFound(false);
    setSessionError(null);
    setAttachments([]);
    setImages([]);
    setUploadError(null);
    setIsSidebarOpen(false);
  };

  const createNewSession = () => {
    if (isChatBusy) return;
    resetConversation();
    onSessionChange?.(null);
  };

  // A click on a conversation of the list: the address changes and the effect below opens it (so Back returns to the previous one).
  const openSession = (sessionId: string) => {
    if (isChatBusy) return;
    if (onSessionChange && sessionId !== routeSessionId) onSessionChange(sessionId);
    else void loadSession(sessionId);
  };

  // The server owns the order of the list, so it is read again after a conversation moves.
  const setListState = async (id: string, change: { pinned?: boolean; archived?: boolean }) => {
    try {
      const response = await apiFetch(`/api/lari/Sessions/${id}`, {
        method: 'PATCH',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(change),
      });
      if (!response.ok) throw new Error(`Update failed with status ${response.status}`);
      // An archived conversation leaves the screen with its row.
      if (change.archived && currentSessionId === id) {
        resetConversation();
        onSessionChange?.(null, { replace: true });
      }
      await fetchSessions();
    } catch (requestError) {
      console.error('Error updating session', requestError);
      setSessionError(t('Could not update this conversation. Please try again.'));
    }
  };

  // Shown at once; put back if the server refuses. A second press on the same rating removes it.
  const rateAnswer = async (runId: string, previous: 'up' | 'down' | null, rating: 'up' | 'down') => {
    const next = previous === rating ? null : rating;
    const apply = (value: 'up' | 'down' | null) => setMessages((current) => current.map((message) => (
      message.role === 'assistant' && message.runId === runId ? { ...message, feedback: value } : message)));
    apply(next);
    try {
      const response = await apiFetch(`/api/lari/Sessions/${currentSessionId}/runs/${runId}/feedback`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ rating: next }),
      });
      if (!response.ok) throw new Error(`Feedback failed with status ${response.status}`);
    } catch (requestError) {
      console.error('Error rating the answer', requestError);
      apply(previous);
      setSessionError(t('Could not save your rating. Please try again.'));
    }
  };

  const deleteSession = async (id: string) => {
    if (isChatBusy) return;
    const title = sessions.find((session) => session.id === id)?.title?.trim();
    const question = title
      ? t('Delete the conversation "{title}"? This cannot be undone.', { title })
      : t('Delete this conversation? This cannot be undone.');
    if (!(await confirm(question, { title: t('Delete conversation') }))) return;

    try {
      const response = await apiFetch(`/api/lari/Sessions/${id}`, { method: 'DELETE' });
      if (!response.ok) throw new Error(`Delete failed with status ${response.status}`);
      setSessions((current) => current.filter((session) => session.id !== id));
      if (currentSessionId === id) {
        resetConversation();
        onSessionChange?.(null, { replace: true });
      }
    } catch (requestError) {
      console.error('Error deleting session', requestError);
      setSessionError(t('Could not delete this conversation. Please try again.'));
    }
  };

  const loadSession = async (sessionId: string) => {
    if (isChatBusy) return;
    stopConversationRef.current();
    if (hasPendingQuestion) resetRunState();
    historyRequestRef.current?.abort();
    const controller = new AbortController();
    const requestId = historyRequestIdRef.current + 1;
    historyRequestIdRef.current = requestId;
    historyRequestRef.current = controller;
    historySettledRef.current = false;
    followedRunRef.current = null;
    shouldFollowMessagesRef.current = true;
    jumpToEndRef.current = true;
    setShowScrollToLatest(false);
    setCurrentSessionId(sessionId);
    setMessages([]);
    olderMessagesRef.current = [];
    setOlderCursor(null);
    setIsHistoryLoading(true);
    setHistoryError(null);
    setIsSessionNotFound(false);
    setIsSidebarOpen(false);

    try {
      // Persisted text is the source of truth. The event log only enriches a
      // loaded answer with tool/delegation detail, so an unavailable event
      // endpoint must never hide the whole conversation.
      const eventsRequest = apiFetch(`/api/lari/Sessions/${sessionId}/history/events`, {
        signal: controller.signal,
      })
        .then((response) => response.ok ? response.json() : [])
        .catch(() => []);
      const historyResponse = await apiFetch(`/api/lari/Sessions/${sessionId}/history`, {
        signal: controller.signal,
      });

      if (historyResponse.status === 404) {
        // Unknown, deleted or another person's conversation: the API answers 404 for all three. That is a state of the screen, not a
        // failure: the composer goes back to a new conversation.
        if (requestId === historyRequestIdRef.current && !controller.signal.aborted) {
          setCurrentSessionId(null);
          setIsSessionNotFound(true);
        }
        return;
      }
      if (!historyResponse.ok) {
        throw new Error(`History request failed with status ${historyResponse.status}`);
      }

      const rawMessages: RawHistoryMessage[] = await historyResponse.json();
      if (requestId !== historyRequestIdRef.current || controller.signal.aborted) return;
      setOlderCursor(readOlderCursor(historyResponse));

      setMessages(reconstructHistory(rawMessages, []));
      sessionChannel.advanceCursor(Math.max(0, ...rawMessages.map((message) => message.sequence ?? 0)));
      void eventsRequest.then((events) => {
        if (requestId === historyRequestIdRef.current && !controller.signal.aborted) {
          const reconstructed = reconstructHistory(rawMessages, events);
          setMessages(reconstructed);
          historySettledRef.current = true;

          // A pending approval is an active runtime, even if the browser was
          // reloaded while it was waiting. Approval will bind this run to the
          // live stream before sending the decision, so subsequent events are
          // not lost in a detached SignalR subscription.
          const pendingMessage = reconstructed.find((message) =>
            message.role === 'assistant'
            && message.toolCalls?.some(tool => tool.status === 'pending_approval'));
          const pendingRunId = pendingMessage?.toolCalls?.find(
            tool => tool.status === 'pending_approval')?.runId
            || pendingMessage?.runId;
          if (pendingRunId) {
            activeAssistantIdRef.current = pendingMessage?.id || null;
          } else if (!findPendingQuestions(reconstructed).length) {
            // The page may have been loaded while the run was going.
            void syncActiveRun(sessionId);
          }
        }
      });
    } catch (requestError) {
      if (!controller.signal.aborted && requestId === historyRequestIdRef.current) {
        console.error('Error loading messages', requestError);
        setHistoryError(t('Could not load this conversation. Please try again.'));
      }
    } finally {
      if (historyRequestRef.current === controller) {
        historyRequestRef.current = null;
        setIsHistoryLoading(false);
      }
    }
  };

  // The address names the open conversation (`/chat/<sessionId>`, a deep link from the list, the approvals screen or a bookmark).
  // When it changes (a click, Back, Forward, a typed address) the chat follows it: it opens that conversation, or returns to a new
  // one when the address is `/`. A change that only records the conversation the chat itself just started is already open and is
  // ignored. While a run is in progress the chat cannot switch, so the address is put back.
  const lastRouteSessionRef = useRef<string | null | undefined>(undefined);
  useEffect(() => {
    if (lastRouteSessionRef.current === routeSessionId) return;
    lastRouteSessionRef.current = routeSessionId;
    const open = currentSessionIdRef.current;
    if (routeSessionId === open) return;
    if (isChatBusyRef.current) {
      onSessionChangeRef.current?.(open, { replace: true });
      return;
    }
    if (routeSessionId) void loadSession(routeSessionId);
    else if (open || isSessionNotFoundRef.current) resetConversation();
    // loadSession and resetConversation are recreated on every render; the effect follows the address only.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [routeSessionId]);

  // A conversation the chat started itself (the first message of a new one) puts its id in the address, replacing the entry.
  useEffect(() => {
    if (!currentSessionId) return;
    setIsSessionNotFound(false);
    if (currentSessionId !== routeSessionIdRef.current) onSessionChangeRef.current?.(currentSessionId, { replace: true });
  }, [currentSessionId]);

  const [editing, setEditing] = useState<EditedMessage | null>(null);
  // The recording behind the text in the message box, and what was written there before it.
  const [voiceDraft, setVoiceDraft] = useState<VoiceNote | null>(null);
  const textBeforeVoiceRef = useRef('');
  // Text that was erased is no longer the spoken one.
  useEffect(() => { if (!input) setVoiceDraft(null); }, [input]);
  // An edit belongs to the conversation it was started in.
  useEffect(() => {
    setEditing((current) => (current && current.sessionId !== currentSessionId ? null : current));
  }, [currentSessionId]);

  const {
    handleSend, handleSendVoice, handleSpokenTurn, handleRetryFailedRun, handleContinueInterruptedRun, loadLargeInputText, handleQuestionResponse,
    handleCancelRun, handleToolApproval, handleRedoRequest, handleAskAgain, handleEditMessage, handleCancelEdit,
  } = useChatRunActions({
    apiFetch, messages, setMessages, input, setInput, attachmentState, isChatBusy, isThrottled,
    setInlineThreshold, maxInputCharacters, chatAgents, selectedAgentId, setAgentUsedBySession, currentSessionId,
    setCurrentSessionId, pendingQuestions, fetchSessions, setHistoryError, handleRunEvent, syncActiveRun,
    startRun, approveTool, respondToQuestion, cancelRun, activeAssistantIdRef, jumpToEndRef, sendCountRef, historySettledRef, confirm,
    editing, setEditing, voiceDraft, setVoiceDraft,
  });

  const conversationActiveRef = useRef(false);
  const { setup: voiceSetup, accept: acceptVoice } = useVoiceSetup(apiFetch);
  const speech = useSpeechPlayer(apiFetch);
  const stopSpeech = speech.stop;
  useEffect(() => stopSpeech(), [currentSessionId, stopSpeech]);

  const reviewTranscript = (text: string, note: VoiceNote) => {
    textBeforeVoiceRef.current = input;
    setInput(input.trim() ? `${input.trimEnd()}\n${text}` : text);
    setVoiceDraft(note);
    window.setTimeout(() => document.getElementById('composer-input')?.focus(), 0);
  };
  const onTranscriptRef = useRef<(text: string, note: VoiceNote) => void>(() => undefined);
  onTranscriptRef.current = (text, note) => {
    if (!voiceSetup?.preferences.sendWithoutReview) {
      reviewTranscript(text, note);
      return;
    }
    void handleSendVoice(text, note).then((sent) => { if (!sent) reviewTranscript(text, note); });
  };
  // Stable, and always the latest screen: the transcription answers seconds after the recording stopped.
  const onTranscript = useCallback((text: string, note: VoiceNote) => onTranscriptRef.current(text, note), []);
  const conversation = useVoiceConversation({
    accessToken,
    sessionId: currentSessionId,
    chat: hasPendingApproval ? 'approval' : isChatBusy || isThrottled ? 'busy' : 'ready',
    sendTurn: handleSpokenTurn,
  });
  const voiceMessage = useVoiceMessage({
    apiFetch, setup: voiceSetup, accept: acceptVoice, sessionId: currentSessionId,
    disabled: !canRun || isChatBusy || isThrottled || conversation.active, disabledReason: decideFirst, onStart: stopSpeech, onTranscript,
  });
  conversationActiveRef.current = conversation.active;
  stopConversationRef.current = () => { if (conversation.active) conversation.stop(); };
  useEffect(() => () => stopConversationRef.current(), [profile?.tenantId]);
  const [askingConversationConsent, setAskingConversationConsent] = useState(false);
  const startConversation = () => {
    stopSpeech();
    if (voiceSetup?.consentAccepted) void conversation.start();
    else setAskingConversationConsent(true);
  };
  const conversationLabel = conversation.active ? t('End conversation') : t('Start a voice conversation');
  // Every message reads this: a new object on each streamed piece would redraw them all.
  const voiceReady = Boolean(voiceSetup);
  const voiceContext = useMemo(() => (voiceReady ? { apiFetch, speech } : null), [voiceReady, apiFetch, speech]);

  // With "read answers aloud" on, the answer of a run that just ended plays by itself.
  const spokenRunRef = useRef(false);
  useEffect(() => {
    const ended = spokenRunRef.current && !isRunning;
    spokenRunRef.current = isRunning;
    // A voice conversation reads the answer itself.
    if (!ended || !voiceSetup?.preferences.readRepliesAloud || conversationActiveRef.current) return;
    const answer = messages[messages.length - 1];
    if (answer?.role !== 'assistant' || answer.status === 'failed' || !answer.content) return;
    void speech.play(answer.id, guardrailChatText(answer.content, getLanguage()));
    // Only the end of a run starts the reading.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isRunning]);

  // The assistant message currently being produced has its runId set from the
  // create response (and refreshed by streamed events). Its trace is only
  // meaningful once the run has settled — hide the entry point while that run
  // is still in flight (only one run runs at a time in this UI).
  const runningMessageId = isRunning ? activeAssistantIdRef.current || undefined : undefined;
  const lastMessage = messages[messages.length - 1];
  const lastMessageId = lastMessage?.id;
  const failedTurn = lastMessage?.role === 'assistant' && lastMessage.status === 'failed'
    ? lastMessage
    : undefined;

  // The functions every message receives keep their identity, so a memoized message is redrawn only when it changes.
  const loadFullText = useStableCallback(loadLargeInputText);
  const openRun = useStableCallback((runId: string) => onOpenRun?.(runId));
  const openPlan = useStableCallback((planId: string) => onOpenPlan?.(planId));
  const rate = useStableCallback(rateAnswer);
  const approveMessageTool = useStableCallback(handleToolApproval);
  const answerQuestion = useStableCallback(handleQuestionResponse);
  const continueRun = useStableCallback(() => void handleContinueInterruptedRun());
  const retryRun = useStableCallback((failed: ChatMessage) => void handleRetryFailedRun(failed));
  const redoRequest = useStableCallback((refusal: ChatMessage) => void handleRedoRequest(refusal));
  const openSpendCeiling = useStableCallback(() => onOpenSpendCeiling?.());
  const askAgain = useStableCallback((answer: ChatMessage) => void handleAskAgain(answer));
  const editMessage = useStableCallback((sent: ChatMessage) => void handleEditMessage(sent));

  const currentSessionTitle =
    sessions.find((session) => session.id === currentSessionId)?.title || t('New conversation');

  // The agent choice sits in the composer, next to the display settings and the message box.
  const defaultChatAgent = chatAgents.find((agent) => agent.isDefault);
  const agentOptions = [
    { value: 'automatic', label: describeAutomaticAgent(defaultChatAgent), short: t('Automatic') },
    ...selectableChatAgents.map((agent) => ({ value: agent.id, label: agent.name, short: agent.name })),
  ];
  const agentDisplayName = (optionId: string) => (optionId === 'automatic'
    ? defaultChatAgent?.name || t('the default agent')
    : chatAgents.find((agent) => agent.id === optionId)?.name || t('the chosen agent'));
  // Only a conversation that already has messages is switched: a new one simply starts with the chosen agent.
  const agentSwitch = currentSessionId && messages.length > 0 && selectedAgentId !== conversationAgentId
    ? { from: agentDisplayName(conversationAgentId), to: agentDisplayName(selectedAgentId) }
    : null;
  const AgentIcon = lariIcons.agent;
  const agentPicker = (
    <Select
      aria-label={t('Choose agent')}
      className="chat-agent-picker chat-agent-picker--composer"
      size="small"
      variant="borderless"
      value={selectedAgentId}
      options={agentOptions}
      optionLabelProp="short"
      onChange={(value) => setSelectedAgentId(String(value))}
      disabled={isChatBusy}
      placement="topLeft"
      popupMatchSelectWidth={false}
      // The list opens one step above the control and stays short, so the welcome text and cards remain readable behind it.
      popupAlign={{ offset: [0, -8] }}
      classNames={{ popup: { root: 'chat-agent-popup' } }}
      listHeight={240}
      prefix={<AgentIcon className="chat-agent-picker__icon" aria-hidden="true" />}
      virtual={false}
      showSearch={{ optionFilterProp: 'label' }}
    />
  );

  useEffect(() => {
    const previous = document.title;
    document.title = `${currentSessionTitle} · Lari.AI`;
    return () => { document.title = previous; };
  }, [currentSessionTitle]);

  return (
    <>
    <div className="lari-app">
      <div
        className={isSidebarOpen ? 'sidebar-scrim sidebar-scrim--visible' : 'sidebar-scrim'}
        onClick={() => setIsSidebarOpen(false)}
        aria-hidden="true"
      />

      <ConversationSidebar
        isOpen={isSidebarOpen}
        onClose={() => setIsSidebarOpen(false)}
        logoSrc={themeMode === 'dark' ? logo : logoLight}
        sessions={sessions}
        isAutomaticTest={isAutomaticTest}
        sessionsNextOffset={sessionsNextOffset}
        showArchived={showArchived}
        isSessionsLoading={isSessionsLoading}
        isLoadingMoreSessions={isLoadingMoreSessions}
        sessionQuery={sessionQuery}
        onQueryChange={setSessionQuery}
        onToggleArchived={() => setShowArchived((current) => !current)}
        onLoadMore={() => void loadMoreSessions()}
        currentSessionId={currentSessionId}
        isChatBusy={isChatBusy}
        busyReason={decideFirst}
        formatTime={formatTime}
        canStart={canRun}
        onNewConversation={createNewSession}
        onOpenSession={openSession}
        onRename={(session, returnFocusTo) => {
          renameReturnRef.current = returnFocusTo;
          setRenameTarget({ id: session.id, name: session.title ?? '' });
        }}
        onSetListState={(id, change) => void setListState(id, change)}
        onDelete={(id) => void deleteSession(id)}
      />

      <main className="chat">
        {/* Always mounted, so a question that arrives is announced. */}
        <div className="sr-only" role="status">
          {hasPendingQuestion ? t('The agent asked a question and is waiting for your answer.') : ''}
        </div>
        <header className="chat-header">
          <div className="chat-header__left">
            <button
              type="button"
              className="icon-button menu-button"
              onClick={() => setIsSidebarOpen(true)}
              aria-label={t('Open conversations')}
              title={t('Open conversations')}
            >
              <History size={20} />
            </button>
            <div className="chat-header__heading">
              {returnLink ? (
                <Button type="link" size="small" className="chat-header__return" icon={<ArrowLeft size={14} aria-hidden />} onClick={returnLink.onClick}>
                  {returnLink.label}
                </Button>
              ) : onOpenHome && (
                <Button type="link" size="small" className="chat-header__return chat-header__return--home" icon={<Home size={14} aria-hidden />} onClick={onOpenHome}>
                  {homeLabel}
                </Button>
              )}
              <div className="chat-header__title-row">
                <h1>{currentSessionTitle}</h1>
                {isRunning && !hasPendingQuestion && <Loader2 size={15} className="spin chat-header__loader" />}
                <ConnectionIndicator status={connectionStatus} onReconnect={reconnect} />
              </div>
            </div>
          </div>

          <div className="header-badges">
            <ChatHeaderMenu
              canStart={canRun}
              isChatBusy={isChatBusy}
              hasConversation={currentSessionId !== null}
              onNewConversation={createNewSession}
              onRename={(returnFocusTo) => {
                if (!currentSessionId) return;
                renameReturnRef.current = returnFocusTo;
                setRenameTarget({ id: currentSessionId, name: sessions.find((session) => session.id === currentSessionId)?.title ?? '' });
              }}
              onArchive={() => { if (currentSessionId) void setListState(currentSessionId, { archived: true }); }}
              chatDisplayMode={chatDisplayMode}
              onChatDisplayModeChange={selectChatDisplayMode}
              memory={conversationMemory.excluded === null ? null : { excluded: conversationMemory.excluded, onToggle: () => void conversationMemory.toggle() }}
              onOpen={() => void conversationMemory.refresh()}
              agentChoice={agentChoice === 'settings' && selectableChatAgents.length > 0
                ? { value: selectedAgentId, options: agentOptions, onChange: setSelectedAgentId }
                : null}
            />
            <UserMenu
              onOpenPreferences={() => onOpenPreferences?.()}
              onOpenAdmin={onOpenAdmin}
              onOpenHome={onOpenHome}
            />
          </div>
        </header>

        <div className="messages" ref={scrollRef} onScroll={handleMessagesScroll} onLoadCapture={followLoadedMedia}>
          <div className="messages__inner">
            {isHistoryLoading && (
              <LariLoader variant="page" label={t('Loading conversation…')} />
            )}

            {olderCursor && !isHistoryLoading && !isSessionNotFound && (
              <div className="messages__older">
                <Button onClick={() => void loadOlderMessages()} loading={isLoadingOlder}>
                  {t('Load older messages')}
                </Button>
              </div>
            )}

            {isSessionNotFound && !isHistoryLoading && (
              <LariEmptyState
                className="chat-not-found"
                title={t('Conversation not found')}
                description={t('It may have been deleted, or it belongs to another account.')}
                action={canRun ? { label: t('New conversation'), onClick: createNewSession } : undefined}
              />
            )}

            {!isHistoryLoading && !historyError && !isSessionNotFound && messages.length === 0 && (
              <section className="welcome">
                <div className="welcome__mark">
                  <Sparkles size={25} />
                </div>
                <h2>{canRun ? t('What can I help you with?') : t('You have read-only access')}</h2>
                {contextLabel && <span className="welcome__context">{t('Talking about: {name}', { name: contextLabel })}</span>}
                <p>
                  {canRun
                    ? t('Ask for a task; I show what I do and ask for your approval before acting.')
                    : t('Open a conversation from the list to read it.')}
                </p>

                {canRun && showSuggestions && <div className="suggestion-grid">
                  {suggestions.map((suggestion) => (
                    <button
                      type="button"
                      className="suggestion-card"
                      key={suggestion.title}
                      onClick={() => {
                        setInput(t(suggestion.description));
                      }}
                    >
                      <span className="suggestion-card__icon">
                        <suggestion.Icon size={15} aria-hidden="true" />
                      </span>
                      <strong>{t(suggestion.title)}</strong>
                      <span>{t(suggestion.description)}</span>
                    </button>
                  ))}
                </div>}
              </section>
            )}

            <VoiceContext.Provider value={voiceContext}>
            {messages.map((message) => (
              <ChatMessageItem
                key={message.id}
                message={message}
                isRunning={isRunning}
                runningMessageId={runningMessageId}
                isLastMessage={message.id === lastMessageId}
                canAct={canRun && !isChatBusy && !isThrottled}
                chatDisplayMode={chatDisplayMode}
                userName={profile?.displayName}
                chatAgents={chatAgents}
                selectedAgentId={selectedAgentId}
                sessionId={currentSessionId}
                inlineThreshold={inlineThreshold}
                apiFetch={apiFetch}
                loadFullText={loadFullText}
                onOpenRun={onOpenRun ? openRun : undefined}
                onOpenPlan={onOpenPlan ? openPlan : undefined}
                onRate={rate}
                onApproveTool={approveMessageTool}
                onAnswerQuestion={answerQuestion}
                onContinue={continueRun}
                onRetry={retryRun}
                onRedoRequest={redoRequest}
                onOpenSpendCeiling={onOpenSpendCeiling ? openSpendCeiling : undefined}
                onAskAgain={askAgain}
                onEdit={editMessage}
              />
            ))}
            </VoiceContext.Provider>

            {sessionChannel.jobs.length > 0 && (
              <div className="lari-job-list">
                {sessionChannel.jobs.map((job) => (
                  <MediaJobProgressCard
                    key={job.jobId}
                    job={job}
                    onDismiss={sessionChannel.dismissJob}
                    onCancel={onCancelMediaJob && currentSessionId ? (jobId) => onCancelMediaJob(jobId, currentSessionId) : undefined}
                  />
                ))}
              </div>
            )}

            {error && !isThrottled && error !== failedTurn?.failureReason && (
              <LariAlert
                className="error-banner"
                action={input.trim() || attachments.length > 0 || images.length > 0
                  ? { label: t('Retry'), onClick: handleSend }
                  : undefined}
              >
                {error}
              </LariAlert>
            )}


            {historyError && (
              <LariAlert
                className="error-banner"
                action={{
                  label: t('Retry'),
                  onClick: () => currentSessionId && void loadSession(currentSessionId),
                }}
              >
                {historyError}
              </LariAlert>
            )}

            {sessionError && (
              <LariAlert
                className="error-banner"
                action={{ label: t('Retry'), onClick: () => void fetchSessions() }}
              >
                {sessionError}
              </LariAlert>
            )}

            {isThrottled && (
              <LariAlert className="error-banner" tone="warning">
                {t('Too many messages sent recently. You can send another message in {seconds}s.', { seconds: throttledSecondsRemaining })}
              </LariAlert>
            )}

          </div>
        </div>

        {!canRun ? (
          <LariAlert className="error-banner" tone="note">
            {t('You can read conversations but not send messages. Ask an administrator for the "{permission}" permission.', { permission: permissionLabel(PERMISSIONS.runsExecute) })}
          </LariAlert>
        ) : <>
        <PendingDecisionChip
          toolIds={messages.flatMap((message) => (message.toolCalls ?? []).filter((tool) => tool.status === 'pending_approval').map((tool) => tool.id))}
        />
        <ChatComposer
          isEditing={editing !== null}
          onCancelEdit={handleCancelEdit}
          showScrollToLatest={showScrollToLatest}
          onScrollToLatest={scrollToLatest}
          attachmentState={attachmentState}
          agentSwitch={agentSwitch}
          // With no other agent there is nothing to choose, so the composer does not show the automatic model.
          agentPicker={selectableChatAgents.length > 0 && agentChoice !== 'settings' ? agentPicker : null}
          onKeepCurrentAgent={() => setSelectedAgentId(conversationAgentId)}
          input={input}
          onInputChange={setInput}
          onSend={handleSend}
          onCancelRun={handleCancelRun}
          isRunning={isRunning}
          isCancelling={isCancelling}
          isChatBusy={isChatBusy}
          isAdjusting={isAdjusting}
          pendingApprovals={pendingApprovals}
          hasPendingQuestion={hasPendingQuestion}
          throttledSecondsRemaining={throttledSecondsRemaining}
          inlineThreshold={inlineThreshold}
          maxInputCharacters={isAdjusting ? MAX_ADJUSTMENT_CHARACTERS : maxInputCharacters}
          sendMode={preferences.sendMode}
          spendNotice={<SpendNotice agentId={selectedAgentId} isRunning={isRunning} />}
          voiceButton={voiceSetup ? (
            <>
              {voiceMessage.button}
              <button
                type="button"
                className="icon-button voice-mic"
                aria-pressed={conversation.active}
                aria-label={conversationLabel}
                title={conversationLabel}
                disabled={!canRun && !conversation.active}
                onClick={() => (conversation.active ? conversation.stop() : startConversation())}
              >
                <AudioLines size={19} aria-hidden />
                <span className="composer__label">{t('Voice conversation')}</span>
              </button>
            </>
          ) : null}
          voicePanel={(
            <>
              <ConversationStrip
                conversation={conversation}
                decisionOpen={messages.some((message) => message.toolCalls?.some((tool) => tool.status === 'pending_approval'))}
              />
              {askingConversationConsent && (
                <VoiceConsentModal
                  onClose={() => setAskingConversationConsent(false)}
                  onAccept={async () => {
                    await acceptVoice();
                    setAskingConversationConsent(false);
                    void conversation.start();
                  }}
                />
              )}
              {voiceMessage.panel}
              {voiceDraft && (
                <VoiceDraftPanel
                  note={voiceDraft}
                  apiFetch={apiFetch}
                  onDiscard={() => {
                    setInput(textBeforeVoiceRef.current);
                    textBeforeVoiceRef.current = '';
                    setVoiceDraft(null);
                  }}
                />
              )}
            </>
          )}
        />
        </>}
      </main>
    </div>
    {renameTarget && (
      <RenameConversationDialog
        currentName={renameTarget.name}
        onSave={(name) => renameSession(renameTarget.id, name)}
        onClose={() => {
          setRenameTarget(null);
          // The menu item that opened the dialog is gone: the focus goes back to the row's menu button.
          const returnTo = renameReturnRef.current;
          window.setTimeout(() => returnTo?.focus(), 0);
        }}
      />
    )}
    </>
  );
}


