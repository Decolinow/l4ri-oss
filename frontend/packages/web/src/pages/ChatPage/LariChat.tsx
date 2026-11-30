import React, { useCallback, useEffect, useRef, useState } from 'react';
import {
  Activity,
  ArrowDown,
  Compass,
  Loader2,
  Menu,
  MessageSquare,
  Paperclip,
  Pencil,
  Send,
  ShieldCheck,
  SlidersHorizontal,
  Sparkles,
  Square,
  Trash2,
  Workflow,
  X,
} from 'lucide-react';
import logo from '../../assets/logo.svg';
import logoLight from '../../assets/logo-light.svg';
import { useOptionalLariTheme } from '../../design-system/theme/LariThemeProvider';
import { AgentRunEventType, ChatAgent, ChatMessage, ChatSession, FileContent, ToolCall } from '../../types';
import { useLari } from '../../hooks/useLari';
import { useAuth } from '../../app/AuthContext';
import { useLariConfirm } from '../../design-system/hooks';
import { LariAlert, LariEmptyState, LariLoader } from '../../design-system/components';
import { UserMenu } from '../../app/UserMenu';
import { useUserPreferences, type ChatDisplayMode } from '../../app/preferences/userPreferences';
import { ConnectionIndicator } from '../../features/chat/ConnectionIndicator';
import { getInitials } from '../../utils/formatting';
import { useFormatters } from '../../hooks/useFormatters';
import { mergeAdjacentTimelineText, messageContainsRunEvent, reduceRunEvent } from '../../features/chat/runEventReducer';
import { RawHistoryMessage, reconstructHistory } from '../../features/chat/reconstructHistory';
import { MarkdownContent } from '../../features/chat/MarkdownContent';
import { FilePreview } from '../../features/chat/FilePreview';
import { ComposerInput } from '../../features/chat/ComposerInput';
import { NewConversationButton } from '../../features/chat/NewConversationButton';
import { useMediaQuery } from '../../hooks/useMediaQuery';
import { RenameConversationDialog } from '../../features/chat/RenameConversationDialog';
import { UserMessageText } from '../../features/chat/UserMessageText';
import {
  counterStartsAt,
  parseChatLimits,
  LONG_INPUT_FILE_CHARACTERS,
  LargeInputExpiredError,
  type LoadedLargeInput,
  largeInputFromRun,
  approximateTokens,
} from '../../features/chat/longInput';
import { RagSourcesView } from '../../features/chat/RagSourcesView';
import { ToolCallView } from '../../features/chat/ToolCallView';
import { ThinkingView } from '../../features/chat/ThinkingView';
import { DelegationView } from '../../features/chat/DelegationView';
import { LariChatMessage } from '../../features/chat/LariChatMessage';
import { AgentActivityView } from '../../features/chat/AgentActivityView';
import { parseRetryAfter } from '../../services/http/retryAfter';
import { useCountdown } from '../../hooks/useCountdown';
import { Popover, Select } from 'antd';
import { lariIcons } from '../../design-system/icons/lariIcons';
import { TruncatedText } from '../../features/chat/TruncatedText';
import { AgentActionGroupView, formatToolAnnotation, groupTimelineActions } from '../../features/chat/AgentActionGroupView';

/** Each suggestion has its own icon, so the three cards read as three different starting points. */
const suggestions = [
  {
    Icon: Compass,
    title: 'Explore the framework',
    description: 'Explain the Lari.AI architecture and its main components.',
  },
  {
    Icon: ShieldCheck,
    title: 'Review an implementation',
    description: 'Analyze this code and suggest quality and security improvements.',
  },
  {
    Icon: Workflow,
    title: 'Plan an automation',
    description: 'Create a plan to automate this workflow using agents and tools.',
  },
];

const MAX_ATTACHMENTS = 10;
const MAX_ATTACHMENT_BYTES = 25 * 1024 * 1024;

/**
 * The label of the "Automatic" choice of the agent selector: the default agent and, when the host reports it, the provider and
 * model it uses for this tenant ("Automatic — DefaultAgent (OpenRouter · model)"), or that none is configured yet.
 */
export const describeAutomaticAgent = (agent: ChatAgent | undefined): string => {
  if (!agent) return 'Automatic';
  const resolved = agent.resolvedProvider;
  if (!resolved) return `Automatic — ${agent.name}`;
  if (resolved.source === 'none') return `Automatic — ${agent.name} (no model provider configured)`;
  const provider = resolved.displayName || resolved.provider || '';
  const detail = [provider, resolved.model].filter(Boolean).join(' · ');
  return detail ? `Automatic — ${agent.name} (${detail})` : `Automatic — ${agent.name}`;
};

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
  initialSessionId,
  onSessionChange,
}: {
  /** Present only when the user may open administration; it appears in the account menu. */
  onOpenAdmin?: () => void;
  /** Opens the Preferences screen from the account menu. */
  onOpenPreferences?: () => void;
  onOpenRun?: (runId: string) => void;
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
  const [sessions, setSessions] = useState<ChatSession[]>([]);
  const [isSessionsLoading, setIsSessionsLoading] = useState(true);
  const [currentSessionId, setCurrentSessionId] = useState<string | null>(null);
  const [messages, setMessages] = useState<ChatMessage[]>([]);
  const [isHistoryLoading, setIsHistoryLoading] = useState(false);
  const [historyError, setHistoryError] = useState<string | null>(null);
  const [sessionError, setSessionError] = useState<string | null>(null);
  // The address named a conversation that does not exist (or is another person's): the chat says so instead of an error to retry.
  const [isSessionNotFound, setIsSessionNotFound] = useState(false);
  const [renameTarget, setRenameTarget] = useState<{ id: string; name: string } | null>(null);
  const [input, setInput] = useState('');
  // The host's own inline limit, learned from the create-run response; until then the default it ships with.
  const [inlineThreshold, setInlineThreshold] = useState(LONG_INPUT_FILE_CHARACTERS);
  // The absolute limit of a message, learned from the host before the first send; unknown (no check) until then.
  const [maxInputCharacters, setMaxInputCharacters] = useState<number | null>(null);
  const [attachments, setAttachments] = useState<FileContent[]>([]);
  const [isUploading, setIsUploading] = useState(false);
  const [isSidebarOpen, setIsSidebarOpen] = useState(false);
  const [isChatSettingsOpen, setIsChatSettingsOpen] = useState(false);
  const chatSettingsButtonRef = useRef<HTMLButtonElement>(null);
  // The conversation list is off-canvas on narrow screens (same breakpoint as the CSS), so the header offers the new-conversation button.
  const isNarrowLayout = useMediaQuery('(max-width: 920px)');
  const [preferences, updatePreferences] = useUserPreferences();
  const chatDisplayMode = preferences.chatDisplayMode;
  const [showScrollToLatest, setShowScrollToLatest] = useState(false);
  const [uploadThrottledUntil, setUploadThrottledUntil] = useState<Date | null>(null);
  const [uploadError, setUploadError] = useState<string | null>(null);
  const [chatAgents, setChatAgents] = useState<ChatAgent[]>([]);
  const [selectedAgentId, setSelectedAgentId] = useState<string>('automatic');
  const selectableChatAgents = chatAgents.filter((agent) => !agent.isDefault);

  const { profile, accessToken, apiFetch, expireSession } = useAuth();
  const { formatNumber, formatTime } = useFormatters();
  const {
    isRunning,
    isCancelling,
    error,
    connectionStatus,
    runsThrottledUntil,
    startRun,
    approveTool,
    cancelRun,
    resetRunState,
    reconnect,
  } = useLari(accessToken, undefined, { onUnauthorized: expireSession });
  const themeMode = useOptionalLariTheme()?.mode ?? 'light';
  const throttledSecondsRemaining = useCountdown(runsThrottledUntil);
  const isThrottled = throttledSecondsRemaining !== null;
  const uploadThrottledSecondsRemaining = useCountdown(uploadThrottledUntil);
  const isUploadThrottled = uploadThrottledSecondsRemaining !== null;
  const { confirm } = useLariConfirm();
  const hasPendingApproval = messages.some((message) =>
    message.role === 'assistant'
    && message.toolCalls?.some((tool) => tool.status === 'pending_approval')
  );
  const isChatBusy = isRunning || hasPendingApproval;
  // The counter only shows for long text; the note that the text becomes a file follows the host's inline limit.
  const showComposerCounter = input.length >= counterStartsAt(inlineThreshold);
  const composerWillAttachFile = input.length > inlineThreshold;
  // Once the person is writing their own message the starter cards step aside: a growing composer never covers them. A card that
  // was just chosen keeps the grid, so the person can still pick another one.
  const showSuggestions = input.trim() === '' || suggestions.some((suggestion) => suggestion.description === input);
  // Over the host's absolute limit the send would be refused with 413, so the composer says so and holds the send.
  const composerOverLimit = maxInputCharacters !== null && input.length > maxInputCharacters;
  const composerDescribedBy = ['composer-help', showComposerCounter ? 'composer-counter' : '', composerWillAttachFile ? 'composer-notice' : '']
    .filter(Boolean)
    .join(' ');
  const scrollRef = useRef<HTMLDivElement>(null);
  const shouldFollowMessagesRef = useRef(true);
  const activeAssistantIdRef = useRef<string | null>(null);
  const fileInputRef = useRef<HTMLInputElement>(null);
  const previousTenantIdRef = useRef<string | undefined>(profile?.tenantId);
  const sessionsRequestRef = useRef<AbortController | null>(null);
  const sessionsRequestIdRef = useRef(0);
  const historyRequestRef = useRef<AbortController | null>(null);
  const historyRequestIdRef = useRef(0);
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

  useEffect(() => {
    const tenantChanged = Boolean(
      previousTenantIdRef.current
      && profile?.tenantId
      && previousTenantIdRef.current !== profile.tenantId
    );

    if (tenantChanged) {
      sessionsRequestRef.current?.abort();
      historyRequestRef.current?.abort();
      sessionsRequestIdRef.current += 1;
      historyRequestIdRef.current += 1;
      resetRunState();
      setCurrentSessionId(null);
      setMessages([]);
      setIsHistoryLoading(false);
      setHistoryError(null);
      setSelectedAgentId('automatic');
      setInput('');
      setAttachments([]);
      setUploadError(null);
      setSessionError(null);
      setIsSessionNotFound(false);
      setRenameTarget(null);
      setIsSidebarOpen(false);
      setUploadThrottledUntil(null);
      onSessionChangeRef.current?.(null, { replace: true });
    }

    previousTenantIdRef.current = profile?.tenantId;
  }, [profile?.tenantId, resetRunState]);

  const fetchSessions = useCallback(async () => {
    sessionsRequestRef.current?.abort();
    const controller = new AbortController();
    const requestId = sessionsRequestIdRef.current + 1;
    sessionsRequestIdRef.current = requestId;
    sessionsRequestRef.current = controller;
    setIsSessionsLoading(true);
    try {
      const response = await apiFetch('/api/lari/Sessions', { signal: controller.signal });
      if (!response.ok) {
        throw new Error(`Sessions request failed with status ${response.status}`);
      }
      if (requestId === sessionsRequestIdRef.current && !controller.signal.aborted) {
        setSessions(await response.json());
        setSessionError(null);
      }
    } catch (requestError) {
      if (!controller.signal.aborted) {
        console.error('Error fetching sessions', requestError);
        setSessionError('Could not load your conversations. Please try again.');
      }
    } finally {
      if (sessionsRequestRef.current === controller) {
        sessionsRequestRef.current = null;
        setIsSessionsLoading(false);
      }
    }
  }, [apiFetch]);

  useEffect(() => {
    fetchSessions();
  }, [fetchSessions, profile?.tenantId]);

  // The host's message limits, so the composer can warn before the first send. Best effort: without them the defaults stay.
  useEffect(() => {
    let cancelled = false;
    apiFetch('/api/lari/chat/limits')
      .then(async (response) => response.ok ? parseChatLimits(await response.json()) : null)
      .then((limits) => {
        if (cancelled || !limits) return;
        setInlineThreshold(limits.inlineInputCharacters);
        setMaxInputCharacters(limits.maxInputCharacters);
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

    const sessionAgentId = typeof session.defaultAgentId === 'string'
      ? session.defaultAgentId
      : session.defaultAgentId?.value;
    if (!sessionAgentId && !session.agentName) {
      setSelectedAgentId('automatic');
      return;
    }
    const sessionAgent = (sessionAgentId
      ? chatAgents.find((agent) => agent.id === sessionAgentId)
      : undefined)
      ?? chatAgents.find((agent) =>
        agent.name.localeCompare(session.agentName || '', undefined, { sensitivity: 'accent' }) === 0
      );
    setSelectedAgentId(sessionAgent?.isDefault ? 'automatic' : sessionAgent?.id || 'automatic');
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

    // Avoid a visible animation on every streamed token. New settled
    // messages still use the smooth behavior from the CSS scroll context.
    scrollMessagesToBottom(element, isRunning ? 'auto' : 'smooth');
  }, [messages, isRunning]);

  // Puts the chat on an empty new conversation. It does not touch the address: the callers that start one do that.
  const resetConversation = () => {
    historyRequestRef.current?.abort();
    historyRequestRef.current = null;
    historyRequestIdRef.current += 1;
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

  const renameSession = async (id: string, name: string) => {
    const response = await apiFetch(`/api/lari/Sessions/${id}`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ title: name }),
    });
    if (!response.ok) {
      const payload = await response.json().catch(() => null) as { message?: string } | null;
      throw new Error(payload?.message || (response.status === 404
        ? 'This conversation no longer exists.'
        : `Could not rename this conversation (${response.status}).`));
    }
    const renamed = await response.json().catch(() => null) as { title?: string | null } | null;
    setSessions((current) => current.map((session) => (
      session.id === id ? { ...session, title: renamed?.title ?? name } : session)));
  };

  const deleteSession = async (id: string, event: React.MouseEvent) => {
    event.stopPropagation();
    if (isChatBusy) return;
    const title = sessions.find((session) => session.id === id)?.title?.trim();
    const subject = title ? `the conversation "${title}"` : 'this conversation';
    if (!(await confirm(`Delete ${subject}? This cannot be undone.`, { title: 'Delete conversation' }))) return;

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
      setSessionError('Could not delete this conversation. Please try again.');
    }
  };

  const loadSession = async (sessionId: string) => {
    if (isChatBusy) return;
    historyRequestRef.current?.abort();
    const controller = new AbortController();
    const requestId = historyRequestIdRef.current + 1;
    historyRequestIdRef.current = requestId;
    historyRequestRef.current = controller;
    shouldFollowMessagesRef.current = true;
    setShowScrollToLatest(false);
    setCurrentSessionId(sessionId);
    setMessages([]);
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

      setMessages(reconstructHistory(rawMessages, []));
      void eventsRequest.then((events) => {
        if (requestId === historyRequestIdRef.current && !controller.signal.aborted) {
          const reconstructed = reconstructHistory(rawMessages, events);
          setMessages(reconstructed);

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
          }
        }
      });
    } catch (requestError) {
      if (!controller.signal.aborted && requestId === historyRequestIdRef.current) {
        console.error('Error loading messages', requestError);
        setHistoryError('Could not load this conversation. Please try again.');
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

  const handleFileUpload = async (event: React.ChangeEvent<HTMLInputElement>) => {
    const files = event.target.files;
    if (!files?.length) return;
    await uploadFiles(Array.from(files));
  };

  // The one way a file reaches a message: the attach button, a drop on the composer and a paste of a copied file all come here.
  const uploadFiles = async (selectedFiles: File[]) => {
    if (!selectedFiles.length || isUploading || isChatBusy || isUploadThrottled) return;
    setUploadThrottledUntil(null);
    setUploadError(null);
    const failedFiles: string[] = [];
    const availableSlots = Math.max(0, MAX_ATTACHMENTS - attachments.length);
    if (selectedFiles.length > availableSlots) {
      setUploadError(`You can attach up to ${MAX_ATTACHMENTS} files per message.`);
      if (fileInputRef.current) fileInputRef.current.value = '';
      return;
    }

    const invalidFiles = selectedFiles.filter((file) => file.size <= 0 || file.size > MAX_ATTACHMENT_BYTES);
    if (invalidFiles.length > 0) {
      setUploadError(
        invalidFiles.length === 1
          ? `${invalidFiles[0].name} is empty or larger than 25 MB.`
          : `${invalidFiles.length} files are empty or larger than 25 MB.`
      );
      if (fileInputRef.current) fileInputRef.current.value = '';
      return;
    }

    setIsUploading(true);
    try {
      for (const file of selectedFiles) {
        const formData = new FormData();
        formData.append('file', file);

        const response = await apiFetch('/api/FileUpload/parse', {
          method: 'POST',
          body: formData,
        });

        if (response.status === 429) {
          // Same throttle treatment as run creation — show a
          // countdown instead of silently dropping the upload.
          setUploadThrottledUntil(parseRetryAfter(response.headers.get('Retry-After')));
          failedFiles.push(file.name);
          break;
        }

        if (response.ok) {
          const data = await response.json();
          setAttachments((current) => [
            ...current,
            {
              fileName: data.fileName,
              content: data.content ?? '',
              fileId: data.fileId,
              sizeBytes: data.sizeBytes,
              lineCount: data.lineCount,
              contentType: data.contentType,
            },
          ]);
        } else {
          failedFiles.push(file.name);
        }
      }
    } catch (uploadError) {
      console.error('Upload failed', uploadError);
      failedFiles.push(selectedFiles[0]?.name || 'selected file');
    } finally {
      setIsUploading(false);
      if (failedFiles.length > 0) {
        setUploadError(
          failedFiles.length === 1
            ? `Could not attach ${failedFiles[0]}. Select it again to retry.`
            : `Could not attach ${failedFiles.length} files. Select them again to retry.`
        );
      }
      if (fileInputRef.current) fileInputRef.current.value = '';
    }
  };

  const handleSend = async () => {
    if ((!input.trim() && attachments.length === 0) || isChatBusy || isThrottled || composerOverLimit) return;
    await sendMessage(input, attachments, false);
  };

  // Sends the question of a failed run again in place of the failed turn. The composer is left
  // alone, so a draft the user already started is not lost.
  const handleRetryFailedRun = async (failedMessage: ChatMessage) => {
    if (isChatBusy || isThrottled) return;
    const failedIndex = messages.findIndex((message) => message.id === failedMessage.id);
    const question = messages
      .slice(0, Math.max(failedIndex, 0))
      .reverse()
      .find((message) => message.role === 'user');
    if (!question) return;

    // From the history a message the host saved as a file holds only its preview; the retry must send what the user wrote.
    let text = question.content;
    if (question.largeInput?.fileId && !question.largeInput.local) {
      try {
        text = (await loadLargeInputText(question.largeInput.fileId)).text;
      } catch (loadError) {
        setHistoryError(loadError instanceof LargeInputExpiredError
          ? 'The original message is no longer available, so it cannot be sent again. Paste it again.'
          : 'The original message could not be loaded to try again.');
        return;
      }
    }

    setMessages((current) => current.filter(
      (message) => message.id !== failedMessage.id && message.id !== question.id));
    await sendMessage(text, question.attachments ?? [], true);
  };

  // The full original of a message the host saved as a file (the history only carries its preview).
  const loadLargeInputText = async (fileId: string): Promise<LoadedLargeInput> => {
    if (!currentSessionId) throw new Error('No conversation is open.');
    const response = await apiFetch(
      `/api/lari/Sessions/${currentSessionId}/large-inputs/${encodeURIComponent(fileId)}`
    );
    // The retention removed the saved file: not an error to retry, the message says so.
    if (response.status === 404) throw new LargeInputExpiredError();
    if (!response.ok) throw new Error(`The message could not be loaded (${response.status}).`);
    const body = await response.json() as { text?: string; modifiedSinceSent?: boolean };
    return { text: body.text ?? '', modifiedSinceSent: body.modifiedSinceSent === true };
  };

  const sendMessage = async (
    draftInput: string,
    draftAttachments: FileContent[],
    isRetry: boolean
  ) => {
    const normalizedInput = draftInput.trim();
    const userMessage: ChatMessage = {
      id: Date.now().toString(),
      role: 'user',
      content: normalizedInput,
      createdAt: new Date().toISOString(),
      attachments: [...draftAttachments],
    };

    setMessages((current) => [...current, userMessage]);
    if (!isRetry) {
      setInput('');
      setAttachments([]);
    }

    const assistantId = `${Date.now()}-assistant`;
    activeAssistantIdRef.current = assistantId;
    setMessages((current) => [
      ...current,
      {
        id: assistantId,
        role: 'assistant',
        content: '',
        toolCalls: [],
        timeline: [],
      },
    ]);

    try {
      const selectedAgent = chatAgents.find((agent) => agent.id === selectedAgentId);
      const run = await startRun(
        {
          ...(selectedAgentId === 'automatic'
            ? { useDefaultAgent: true }
            : selectedAgent
              ? { agentName: selectedAgent.name }
              : { useDefaultAgent: true }),
          input: userMessage.content,
          fileContents: userMessage.attachments,
          sessionId: currentSessionId,
        },
        (event) => {
          if (
            event.type === AgentRunEventType.RunCreated
            && event.data?.sessionId
            && !currentSessionId
          ) {
            setCurrentSessionId(event.data.sessionId);
            fetchSessions();
          }

          setMessages((current) => {
            const assistantMessage = current.find((message) => message.id === assistantId);
            if (!assistantMessage) return current;

            const next = reduceRunEvent(assistantMessage, event);

            return current.map((message) =>
              message.id === assistantId ? next : message
            );
          });
        }
      );
      // The runtime currently starts with RunStarted (there is no guaranteed
      // RunCreated event), so bind the returned id immediately. This makes
      // Stop reliable during the gap before the first streamed event arrives.
      // The host says what it did with the message (saved as a file, with which delivery, and its own inline limit), so the badge
      // reports that instead of a guess from the length.
      if (typeof run.inlineInputCharacters === 'number') setInlineThreshold(run.inlineInputCharacters);
      setMessages((current) =>
        current.map((message) => {
          if (message.id === assistantId) return { ...message, runId: run.runId };
          if (message.id === userMessage.id && run.largeInput) return { ...message, largeInput: largeInputFromRun(run.largeInput) };
          return message;
        })
      );
      if (!currentSessionId && run.sessionId) {
        setCurrentSessionId(run.sessionId);
        await fetchSessions();
      }
    } catch (runError) {
      console.error(runError);
      activeAssistantIdRef.current = null;
      setMessages((current) =>
        current.filter((message) => message.id !== userMessage.id && message.id !== assistantId));
      if (!isRetry) {
        setInput(draftInput);
        setAttachments(draftAttachments);
      }
    }
  };

  const handleCancelRun = async () => {
    const runningMessage = messages.find(
      (message) => message.id === activeAssistantIdRef.current
        && message.role === 'assistant'
        && message.runId
    );
    if (!runningMessage?.runId) return;
    try {
      await cancelRun(runningMessage.runId);
    } catch (cancelError) {
      console.error(cancelError);
    }
  };

  const handleToolApproval = async (
    message: ChatMessage,
    tool: ToolCall,
    approved: boolean
  ) => {
    const runId = tool.runId || message.runId;
    const toolCallId = tool.toolCallId || tool.id;
    if (!runId) return;

    await approveTool(runId, toolCallId, approved, handleRunEvent);
  };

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
  const isFailureText = (message: ChatMessage, text: string | undefined) =>
    message.status === 'failed' && !!text && text === message.failureReason;

  const currentSessionTitle =
    sessions.find((session) => session.id === currentSessionId)?.title || 'New conversation';

  // The agent choice sits in the composer, next to the display settings and the message box.
  const defaultChatAgent = chatAgents.find((agent) => agent.isDefault);
  const agentOptions = [
    { value: 'automatic', label: describeAutomaticAgent(defaultChatAgent), short: 'Automatic' },
    ...selectableChatAgents.map((agent) => ({ value: agent.id, label: agent.name, short: agent.name })),
  ];
  const AgentIcon = lariIcons.agent;
  const agentPicker = (
    <Select
      aria-label="Choose agent"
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
    />
  );

  useEffect(() => {
    const previous = document.title;
    document.title = `${currentSessionTitle} · Lari.AI`;
    return () => { document.title = previous; };
  }, [currentSessionTitle]);

  // The display-settings popover is a dialog: Escape closes it and returns focus to its button.
  useEffect(() => {
    if (!isChatSettingsOpen) return undefined;
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        setIsChatSettingsOpen(false);
        chatSettingsButtonRef.current?.focus();
      }
    };
    document.addEventListener('keydown', onKeyDown);
    return () => document.removeEventListener('keydown', onKeyDown);
  }, [isChatSettingsOpen]);

  return (
    <>
    <div className="lari-app">
      <div
        className={isSidebarOpen ? 'sidebar-scrim sidebar-scrim--visible' : 'sidebar-scrim'}
        onClick={() => setIsSidebarOpen(false)}
        aria-hidden="true"
      />

      <aside className={isSidebarOpen ? 'sidebar sidebar--open' : 'sidebar'}>
        <div className="sidebar__brand">
          <img src={themeMode === 'dark' ? logo : logoLight} alt="Lari.AI" className="brand-logo" />
          <button
            type="button"
            className="icon-button sidebar__close"
            onClick={() => setIsSidebarOpen(false)}
            aria-label="Close menu"
          >
            <X size={19} />
          </button>
        </div>

        <NewConversationButton onClick={createNewSession} disabled={isChatBusy} />

        <div className="sidebar__section-title">
          <span>Recent conversations</span>
          <span>{sessions.length}</span>
        </div>

        <nav className="session-list" aria-label="Recent conversations" aria-busy={isSessionsLoading}>
          {isSessionsLoading ? (
            <div className="session-list__empty">
              <LariLoader variant="inline" label="Loading conversations…" delayMs={0} />
            </div>
          ) : sessions.length === 0 ? (
            <div className="session-list__empty">
              <MessageSquare size={18} />
              <p>Your conversations will appear here.</p>
            </div>
          ) : (
            <div className="session-list__items">
              {sessions.map((session) => (
                <div
                  key={session.id}
                  className={
                    currentSessionId === session.id
                      ? 'session-item session-item--active'
                      : 'session-item'
                  }
                >
                  <button
                    type="button"
                    className="session-item__main"
                    aria-current={currentSessionId === session.id ? 'true' : undefined}
                    onClick={() => openSession(session.id)}
                    disabled={isChatBusy}
                  >
                    <MessageSquare size={15} />
                    <TruncatedText text={session.title || 'Untitled conversation'} />
                  </button>
                  <button
                    type="button"
                    className="icon-button icon-button--tiny session-item__rename"
                    onClick={() => setRenameTarget({ id: session.id, name: session.title ?? '' })}
                    aria-label={`Rename ${session.title || 'conversation'}`}
                  >
                    <Pencil size={14} />
                  </button>
                  <button
                    type="button"
                    className="icon-button icon-button--tiny session-item__delete"
                    onClick={(event) => deleteSession(session.id, event)}
                    disabled={isChatBusy}
                    aria-label={`Delete ${session.title || 'conversation'}`}
                  >
                    <Trash2 size={14} />
                  </button>
                </div>
              ))}
            </div>
          )}
        </nav>
      </aside>

      <main className="chat">
        <header className="chat-header">
          <div className="chat-header__left">
            <button
              type="button"
              className="icon-button menu-button"
              onClick={() => setIsSidebarOpen(true)}
              aria-label="Open menu"
            >
              <Menu size={20} />
            </button>
            <div className="chat-header__heading">
              <div className="chat-header__title-row">
                <h1>{currentSessionTitle}</h1>
                {isRunning && <Loader2 size={15} className="spin chat-header__loader" />}
                <ConnectionIndicator status={connectionStatus} onReconnect={reconnect} />
              </div>
            </div>
          </div>

          <div className="header-badges">
            {isNarrowLayout && (
              <NewConversationButton variant="compact" onClick={createNewSession} disabled={isChatBusy} />
            )}
            <UserMenu
              onOpenPreferences={() => onOpenPreferences?.()}
              onOpenAdmin={onOpenAdmin}
            />
          </div>
        </header>

        <div className="messages" ref={scrollRef} onScroll={handleMessagesScroll}>
          <div className="messages__inner">
            {isHistoryLoading && (
              <LariLoader variant="page" label="Loading conversation…" />
            )}

            {isSessionNotFound && !isHistoryLoading && (
              <LariEmptyState
                className="chat-not-found"
                title="Conversation not found"
                description="It may have been deleted, or it belongs to another account."
                action={{ label: 'New conversation', onClick: createNewSession }}
              />
            )}

            {!isHistoryLoading && !historyError && !isSessionNotFound && messages.length === 0 && (
              <section className="welcome">
                <div className="welcome__mark">
                  <Sparkles size={25} />
                </div>
                <h2>Where good ideas<br />gain autonomy.</h2>
                <p>
                  Chat with your agent, attach context, and follow tools, approvals,
                  and sources in real time.
                </p>

                {showSuggestions && <div className="suggestion-grid">
                  {suggestions.map((suggestion) => (
                    <button
                      type="button"
                      className="suggestion-card"
                      key={suggestion.title}
                      onClick={() => {
                        setInput(suggestion.description);
                      }}
                    >
                      <span className="suggestion-card__icon">
                        <suggestion.Icon size={15} aria-hidden="true" />
                      </span>
                      <strong>{suggestion.title}</strong>
                      <span>{suggestion.description}</span>
                    </button>
                  ))}
                </div>}
              </section>
            )}

            {messages.map((message) => {
              const toolCalls = Array.from(
                new Map(
                  (message.toolCalls || []).map((toolCall) => [toolCall.id, toolCall])
                ).values()
              );
              const timeline = message.role === 'assistant'
                ? message.timeline?.length
                  ? mergeAdjacentTimelineText(message.timeline)
                  : toolCalls.length
                    ? toolCalls.map((toolCall) => ({
                      id: `tool-${toolCall.id}`,
                      kind: 'tool' as const,
                      sequence: toolCall.sequence,
                      toolCallId: toolCall.id,
                    }))
                    : null
                : null;
              const displayTimeline = timeline
                ? chatDisplayMode === 'default'
                  ? groupTimelineActions(timeline)
                  : timeline.map((item) => ({ kind: 'timeline-item' as const, item }))
                : null;
              const lastTimelineItem = timeline?.[timeline.length - 1];
              const lastTimelineTool = lastTimelineItem?.kind === 'tool'
                ? toolCalls.find((tool) => tool.id === lastTimelineItem.toolCallId)
                : undefined;
              const hasActiveActivity = lastTimelineItem?.kind === 'thinking'
                || (lastTimelineItem?.kind === 'activity'
                  && lastTimelineItem.status === 'running')
                || (lastTimelineItem?.kind === 'delegation'
                  && lastTimelineItem.status === 'running')
                || (lastTimelineItem?.kind === 'tool'
                  && (lastTimelineTool?.status === 'executing'
                    || lastTimelineTool?.status === 'pending_approval'));
              const showResponsePlaceholder = message.role === 'assistant'
                && isRunning
                && !message.content
                && !hasActiveActivity;

              return (
                <LariChatMessage
                  key={message.id}
                  role={message.role}
                  avatar={message.role === 'user'
                    ? getInitials(profile?.displayName)
                    : <Sparkles size={16} />}
                >
                    <div className="message__meta">
                      <strong>
                        {message.role === 'user'
                          ? 'You'
                          : (message.agentName
                            || (selectedAgentId === 'automatic'
                            ? chatAgents.find((agent) => agent.isDefault)?.name || 'Default Agent'
                            : chatAgents.find((agent) => agent.id === selectedAgentId)?.name || 'Agent'))}
                      </strong>
                      <span>
                        {formatTime(message.createdAt)
                          || (message.role === 'assistant' && isRunning
                            ? 'Responding…'
                            : 'Now')}
                      </span>
                        {message.role === 'assistant'
                          && message.runId
                        && !isRunning
                        && (
                          <button
                            type="button"
                            className="message__trace-link"
                            onClick={() => onOpenRun?.(message.runId!)}
                            title={`Open the run trace for ${message.runId}`}
                          >
                            <Activity size={11} />
                            View trace
                          </button>
                        )}
                    </div>

                    {displayTimeline ? (
                      <div className={`message__timeline${chatDisplayMode === 'default' ? ' message__timeline--default' : ''}`}>
                        {displayTimeline.map((entry, index) => {
                          if (entry.kind === 'action-group') {
                            return (
                              <AgentActionGroupView
                                key={entry.id}
                                items={entry.items}
                                isActive={isRunning
                                  && message.id === runningMessageId
                                  && index === displayTimeline.length - 1}
                                toolCalls={toolCalls}
                                onApproveTool={(tool, approved) => handleToolApproval(message, tool, approved)}
                              />
                            );
                          }

                          const item = entry.item;
                          if (item.kind === 'content' && item.content) {
                            // The failure notice below shows this text; do not repeat it as an answer.
                            if (isFailureText(message, item.content)) return null;
                            const isStreamingAnswer = isRunning
                              && message.id === runningMessageId
                              && item.id === lastTimelineItem?.id;
                            return (
                              <div
                                className={
                                  isStreamingAnswer
                                    ? 'message__bubble message__bubble--answer message__bubble--streaming'
                                    : 'message__bubble message__bubble--answer'
                                }
                                key={item.id}
                                aria-live={isStreamingAnswer ? 'polite' : undefined}
                              >
                                <MarkdownContent markdown={item.content} />
                                {isStreamingAnswer && (
                                  <span className="streaming-cursor" aria-hidden="true" />
                                )}
                              </div>
                            );
                          }

                          if (item.kind === 'thinking') {
                            return (
                              <ThinkingView
                                key={item.id}
                                item={item}
                                isStreaming={
                                  isRunning && message.id === runningMessageId && item.id === lastTimelineItem?.id
                                }
                              />
                            );
                          }

                          if (item.kind === 'activity') {
                            return (
                              <AgentActivityView
                                key={item.id}
                                item={item}
                                isStreaming={
                                  isRunning
                                  && message.id === runningMessageId
                                  && item.status === 'running'
                                }
                              />
                            );
                          }

                          if (item.kind === 'delegation') {
                            return (
                              <DelegationView
                                key={item.id}
                                item={item}
                                isStreaming={
                                  isRunning
                                  && message.id === runningMessageId
                                  && item.status === 'running'
                                }
                                toolCalls={toolCalls}
                                onApproveTool={(tool, approved) =>
                                  handleToolApproval(message, tool, approved)}
                              />
                            );
                          }

                          const tool = toolCalls.find(
                            (toolCall) => toolCall.id === item.toolCallId
                          );
                          return tool ? (
                            <div className="message__tools" key={item.id}>
                              <ToolCallView
                                tool={tool}
                                displayLabel={formatToolAnnotation(tool.annotation, tool.arguments, tool.annotationText)}
                                onApprove={(approved) =>
                                  handleToolApproval(message, tool, approved)}
                              />
                            </div>
                          ) : null;
                        })}

                        {showResponsePlaceholder && (
                          <div className="response-placeholder" role="status" aria-label="Preparing response">
                            <span className="response-placeholder__dots thinking-dots" aria-hidden="true">
                              <span />
                              <span />
                              <span />
                            </span>
                            <span>Preparing response</span>
                          </div>
                        )}
                      </div>
                    ) : (
                      <>
                        <div className={message.role === 'assistant'
                          ? 'message__bubble message__bubble--answer'
                          : 'message__bubble'}>
                          {message.content && !isFailureText(message, message.content) ? (
                            message.role === 'user'
                              ? <UserMessageText message={message} loadFullText={loadLargeInputText} inlineThreshold={inlineThreshold} />
                              : <MarkdownContent markdown={message.content} />
                          ) : showResponsePlaceholder ? (
                            <div className="response-placeholder" role="status" aria-label="Preparing response">
                              <span className="response-placeholder__dots thinking-dots" aria-hidden="true">
                                <span />
                                <span />
                                <span />
                              </span>
                              <span>Preparing response</span>
                            </div>
                          ) : null}

                          {!!message.attachments?.length && (
                            <div className="message__attachments">
                              {message.attachments.map((file, index) => (
                                <FilePreview key={`${file.fileName}-${index}`} file={file} />
                              ))}
                            </div>
                          )}

                          {!!message.ragSources?.length && (
                            <RagSourcesView sources={message.ragSources} />
                          )}
                        </div>

                        {!!toolCalls.length && (
                          <div className="message__tools">
                            {toolCalls.map((tool) => (
                              <ToolCallView
                                key={tool.id}
                                tool={tool}
                                onApprove={(approved) =>
                                  handleToolApproval(message, tool, approved)}
                              />
                            ))}
                          </div>
                        )}
                      </>
                    )}

                    {message.role === 'assistant' && message.status === 'failed' && message.id !== runningMessageId && (
                      <LariAlert
                        className="message__failure"
                        action={message.id === lastMessageId && !isChatBusy && !isThrottled
                          ? { label: 'Retry', onClick: () => void handleRetryFailedRun(message) }
                          : undefined}
                      >
                        <strong>The run failed.</strong>{' '}
                        {message.failureReason}
                      </LariAlert>
                    )}
                </LariChatMessage>
              );
            })}

            {error && !isThrottled && error !== failedTurn?.failureReason && (
              <LariAlert
                className="error-banner"
                action={input.trim() || attachments.length > 0
                  ? { label: 'Retry', onClick: handleSend }
                  : undefined}
              >
                {error}
              </LariAlert>
            )}

            {historyError && (
              <LariAlert
                className="error-banner"
                action={{
                  label: 'Retry',
                  onClick: () => currentSessionId && void loadSession(currentSessionId),
                }}
              >
                {historyError}
              </LariAlert>
            )}

            {sessionError && (
              <LariAlert
                className="error-banner"
                action={{ label: 'Retry', onClick: () => void fetchSessions() }}
              >
                {sessionError}
              </LariAlert>
            )}

            {isThrottled && (
              <LariAlert className="error-banner" tone="warning">
                Too many messages sent recently. You can send another message in{' '}
                {throttledSecondsRemaining}s.
              </LariAlert>
            )}

            {isUploadThrottled && (
              <LariAlert className="error-banner" tone="warning">
                Too many uploads sent recently. You can attach another file in{' '}
                {uploadThrottledSecondsRemaining}s.
              </LariAlert>
            )}

            {uploadError && !isUploadThrottled && (
              <LariAlert className="error-banner">{uploadError}</LariAlert>
            )}
          </div>

          {showScrollToLatest && (
            <button
              type="button"
              className="scroll-latest"
              onClick={scrollToLatest}
              aria-label="Scroll to latest message"
            >
              <ArrowDown size={15} />
              <span>Latest</span>
            </button>
          )}
        </div>

        <footer className="composer-dock">
          <div className="composer-wrap">
            {!!attachments.length && (
              <div className="attachment-list">
                {attachments.map((file, index) => (
                  <FilePreview
                    key={`${file.fileName}-${index}`}
                    file={file}
                    onRemove={() =>
                      setAttachments((current) =>
                        current.filter((_, attachmentIndex) => attachmentIndex !== index)
                      )
                    }
                  />
                ))}
              </div>
            )}

            <div className={isChatBusy || isThrottled ? 'composer composer--disabled' : 'composer'}>
              <ComposerInput
                id="composer-input"
                value={input}
                onValueChange={setInput}
                onSubmit={handleSend}
                sendMode={preferences.sendMode}
                onDrop={(event) => {
                  if (!event.dataTransfer?.files?.length) return;
                  event.preventDefault();
                  void uploadFiles(Array.from(event.dataTransfer.files));
                }}
                onDragOver={(event) => {
                  if (event.dataTransfer?.types?.includes('Files')) event.preventDefault();
                }}
                onPaste={(event) => {
                  // A copied file attaches like a chosen one; pasted text stays in the box however long it is.
                  const pasted = Array.from(event.clipboardData?.files ?? []);
                  if (!pasted.length) return;
                  event.preventDefault();
                  void uploadFiles(pasted);
                }}
                placeholder={
                  isThrottled
                    ? `You can send another message in ${throttledSecondsRemaining}s...`
                    : 'Ask Lari.AI anything...'
                }
                aria-label="Message"
                aria-describedby={composerDescribedBy}
                disabled={isChatBusy || isThrottled}
              />

              {/* The live region is always mounted: a notice that is inserted already filled (a large paste) is not announced. */}
              <div className={showComposerCounter ? 'composer__status composer__status--visible' : 'composer__status'}>
                {showComposerCounter && (
                  <span className="composer__counter" id="composer-counter">
                    {formatNumber(input.length)} characters · about {formatNumber(approximateTokens(input.length))} tokens
                    {!composerWillAttachFile && ` · over ${formatNumber(inlineThreshold)} it is attached as a file`}
                  </span>
                )}
                <span className={composerOverLimit ? 'composer__notice composer__notice--error' : 'composer__notice'} id="composer-notice" role="status" aria-live="polite">
                  {composerOverLimit
                    ? `This message is over the limit of ${formatNumber(maxInputCharacters ?? 0)} characters and cannot be sent`
                    : composerWillAttachFile ? 'Long text is attached as a file for the agent' : ''}
                </span>
              </div>

              <div className="composer__toolbar">
                <div className="composer__actions">
                  <input
                    type="file"
                    multiple
                    hidden
                    accept="text/plain,text/csv,text/markdown,application/json,application/pdf,application/vnd.openxmlformats-officedocument.wordprocessingml.document,application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
                    aria-label="Attach files"
                    ref={fileInputRef}
                    onChange={handleFileUpload}
                  />
                  <button
                    type="button"
                    className="icon-button attach-button"
                    onClick={() => fileInputRef.current?.click()}
                    disabled={isUploading || isChatBusy || isUploadThrottled}
                    aria-label={isUploading ? 'Uploading files' : 'Attach files'}
                    title={isUploading ? 'Uploading files' : 'Attach files'}
                  >
                    {isUploading ? <Loader2 size={19} className="spin" /> : <Paperclip size={19} />}
                  </button>
                  {agentPicker}
                  <Popover
                    placement="topLeft"
                    trigger="click"
                    open={isChatSettingsOpen}
                    onOpenChange={setIsChatSettingsOpen}
                    title="Chat display"
                    content={(
                      <div id="chat-display-settings" className="chat-display-settings" role="dialog" aria-label="Chat display settings">
                        <p>Choose how agent work appears in this conversation.</p>
                        <div className="chat-display-settings__options" role="radiogroup" aria-label="Chat display mode">
                          <label className="chat-display-choice">
                            <input
                              type="radio"
                              name="chat-display-mode"
                              value="default"
                              checked={chatDisplayMode === 'default'}
                              onChange={() => selectChatDisplayMode('default')}
                            />
                            <span className="chat-display-choice__copy">
                              <strong>Default</strong>
                              <small>Show agent replies and keep work details in compact activity groups.</small>
                            </span>
                          </label>
                          <label className="chat-display-choice">
                            <input
                              type="radio"
                              name="chat-display-mode"
                              value="debug"
                              checked={chatDisplayMode === 'debug'}
                              onChange={() => selectChatDisplayMode('debug')}
                            />
                            <span className="chat-display-choice__copy">
                              <strong>Debug</strong>
                              <small>Show reasoning, tool calls, results, and lifecycle activity as separate cards.</small>
                            </span>
                          </label>
                        </div>
                      </div>
                    )}
                  >
                    <button
                      ref={chatSettingsButtonRef}
                      type="button"
                      className="icon-button composer-settings-button"
                      data-display-mode={chatDisplayMode}
                      aria-label="Chat display settings"
                      aria-haspopup="dialog"
                      aria-expanded={isChatSettingsOpen}
                      aria-controls="chat-display-settings"
                      title={chatDisplayMode === 'debug' ? 'Chat display settings (debug view on)' : 'Chat display settings'}
                    >
                      <SlidersHorizontal size={17} aria-hidden="true" />
                    </button>
                  </Popover>
                  <span className="composer__hint" id="composer-help">
                    {preferences.sendMode === 'modifier'
                      ? 'Ctrl + Enter to send · Enter for a new line'
                      : 'Enter to send · Shift + Enter for a new line'}
                  </span>
                </div>

                {isRunning ? (
                  <button
                    type="button"
                    className="send-button send-button--stop"
                    onClick={handleCancelRun}
                    disabled={isCancelling}
                    aria-label={isCancelling ? 'Stopping run' : 'Cancel run'}
                    title={isCancelling ? 'Stopping run…' : 'Cancel run'}
                  >
                    {isCancelling
                      ? <Loader2 size={16} className="spin" />
                      : <Square size={16} fill="currentColor" />}
                  </button>
                ) : (
                  <button
                    type="button"
                    className="send-button"
                    onClick={handleSend}
                    disabled={(!input.trim() && attachments.length === 0) || isChatBusy || isThrottled || composerOverLimit}
                    aria-label="Send message"
                  >
                    <Send size={18} />
                  </button>
                )}
              </div>
            </div>
            <p className="composer-note">
              Lari.AI can make mistakes. Review important information.
            </p>
          </div>
        </footer>
      </main>
    </div>
    {renameTarget && (
      <RenameConversationDialog
        currentName={renameTarget.name}
        onSave={(name) => renameSession(renameTarget.id, name)}
        onClose={() => setRenameTarget(null)}
      />
    )}
    </>
  );
}


