import { changedArgumentNames, findAdjustableApproval, isApprovalText, MAX_ADJUSTMENT_CHARACTERS } from './pendingAdjustment';
import { useEffect, useRef, useState } from 'react';
import type { Dispatch, MutableRefObject, SetStateAction } from 'react';
import { AgentRunEventType, type ChatAgent, type ChatImageAttachment, type ChatMessage, type ChatTimelineItem, type FileContent, type ToolCall, type UserQuestionAnswer, type UserQuestionStatus } from '../../types';
import type { ApprovalValues } from '../../types/chat';
import type { useLari } from '../../hooks/useLari';
import { normalizeAgentRunEvent } from '../../utils/normalizeRunEvent';
import { reduceRunEvent } from './runEventReducer';
import { settleUserQuestion, type PendingQuestion } from './userQuestions';
import { LargeInputExpiredError, largeInputFromRun, type LoadedLargeInput } from './longInput';
import type { useChatAttachments } from './useChatAttachments';
import type { useLariConfirm } from '../../design-system/hooks';
import { t } from '../../i18n';
import type { VoiceNote } from './voice/voiceClient';

// How often the events of a run that a new message replaced are read before its card is closed without them.
const SUPERSEDED_EVENT_READS = 5;
const SUPERSEDED_EVENT_RETRY_MS = 400;

type Run = ReturnType<typeof useLari>;

/** A sent message being changed: sending it replaces it and everything after it in that conversation. */
export interface EditedMessage {
  sessionId: string;
  messageId: string;
}

interface ChatRunActionsContext {
  apiFetch: (path: string, init?: RequestInit) => Promise<Response>;
  messages: ChatMessage[];
  setMessages: Dispatch<SetStateAction<ChatMessage[]>>;
  input: string;
  setInput: Dispatch<SetStateAction<string>>;
  attachmentState: ReturnType<typeof useChatAttachments>;
  confirm: ReturnType<typeof useLariConfirm>['confirm'];
  /** The sent message the composer holds to be changed, or null. */
  editing: EditedMessage | null;
  setEditing: Dispatch<SetStateAction<EditedMessage | null>>;
  isChatBusy: boolean;
  isThrottled: boolean;
  setInlineThreshold: Dispatch<SetStateAction<number>>;
  maxInputCharacters: number | null;
  chatAgents: ChatAgent[];
  selectedAgentId: string;
  setAgentUsedBySession: Dispatch<SetStateAction<Record<string, string>>>;
  currentSessionId: string | null;
  setCurrentSessionId: Dispatch<SetStateAction<string | null>>;
  pendingQuestions: readonly PendingQuestion[];
  fetchSessions: () => Promise<void>;
  setHistoryError: Dispatch<SetStateAction<string | null>>;
  handleRunEvent: (event: Parameters<typeof reduceRunEvent>[1]) => void;
  syncActiveRun: (sessionId: string, known?: boolean) => Promise<void>;
  startRun: Run['startRun'];
  approveTool: Run['approveTool'];
  respondToQuestion: Run['respondToQuestion'];
  cancelRun: Run['cancelRun'];
  activeAssistantIdRef: MutableRefObject<string | null>;
  jumpToEndRef: MutableRefObject<boolean>;
  sendCountRef: MutableRefObject<number>;
  historySettledRef: MutableRefObject<boolean>;
  /** The recording behind the text in the message box, or null when it was typed. */
  voiceDraft: VoiceNote | null;
  setVoiceDraft: Dispatch<SetStateAction<VoiceNote | null>>;
}

interface TypedChange {
  sessionId: string | null;
  toolId: string;
  toolName: string;
  arguments: string;
  text: string;
  request: string;
  adjusts?: { runId: string; toolCallId: string };
  /** The change went as a message of its own, and then got its answer. */
  resent?: boolean;
  answered?: boolean;
}

/** What the person can do with a run from the chat: send, retry, continue, stop, approve a call and answer a question. */
export function useChatRunActions({
  apiFetch, messages, setMessages, input, setInput, attachmentState, isChatBusy, isThrottled,
  setInlineThreshold, maxInputCharacters, chatAgents, selectedAgentId, setAgentUsedBySession, currentSessionId,
  setCurrentSessionId, pendingQuestions, fetchSessions, setHistoryError, handleRunEvent, syncActiveRun,
  startRun, approveTool, respondToQuestion, cancelRun, activeAssistantIdRef, jumpToEndRef, sendCountRef, historySettledRef, confirm,
  editing, setEditing, voiceDraft, setVoiceDraft,
}: ChatRunActionsContext) {
  const { attachments, setAttachments, images, setImages } = attachmentState;
  // A second click must not discard or send while the discard of the first one is on its way.
  const replacingRef = useRef(false);
  // What was typed to change a waiting call, until a new request replaces it or the change is known to have failed.
  const [typedChange, setTypedChange] = useState<TypedChange | null>(null);

  // A refusal can end the run without a new proposal (a specialist stops there). The typed change then goes as the person's
  // next message, pointing at the refused call: on its own the change reads as another request ("rename it to...").
  // Only a new request of the same call counts as the change; anything else is reported, with a way to ask again.
  useEffect(() => {
    if (!typedChange) return;
    if (typedChange.sessionId !== currentSessionId) {
      setTypedChange(null);
      return;
    }
    const proposed = messages.flatMap((message) => message.toolCalls ?? []).find(
      (tool) => tool.status === 'pending_approval' && tool.id !== typedChange.toolId);
    const typed = (failed: boolean): ChatMessage => ({
      id: `${Date.now()}-change`, role: 'user', content: typedChange.text, createdAt: new Date().toISOString(),
      ...(failed ? { declinedRequest: true, adjustmentFailed: true, redoText: typedChange.request } : {}),
    });
    // The message sent again is already on screen: a change that did not happen is reported on it, not on a copy.
    const markResent = (current: ChatMessage[]) => {
      const sent = [...current].reverse().find((message) => message.role === 'user' && message.content === typedChange.text);
      return sent
        ? current.map((message) => (message === sent
          ? { ...message, declinedRequest: true, adjustmentFailed: true, redoText: typedChange.request }
          : message))
        : [...current, typed(true)];
    };
    if (proposed) {
      setTypedChange(null);
      const applied = proposed.toolName === typedChange.toolName;
      const changed = applied ? changedArgumentNames(typedChange.arguments, proposed.arguments) : [];
      setMessages((current) => {
        const marked = current.map((message) => (message.toolCalls?.some((tool) => tool.id === proposed.id)
          ? { ...message, toolCalls: message.toolCalls.map((tool) => (tool.id === proposed.id ? { ...tool, changedArguments: changed } : tool)) }
          : message));
        if (!typedChange.resent) return [...marked, typed(!applied)];
        return applied ? marked : markResent(marked);
      });
      return;
    }
    if (isChatBusy || pendingQuestions.length > 0) return;
    if (typedChange.resent) {
      if (!typedChange.answered) return;
      setTypedChange(null);
      setMessages(markResent);
      return;
    }
    setTypedChange({ ...typedChange, resent: true });
    // Only what the person typed is sent as their message; the server tells the model which call it changes.
    void sendMessage(typedChange.text, [], [], true, undefined, undefined, typedChange.adjusts).then((sent) => {
      if (sent) setTypedChange((current) => current && { ...current, answered: true });
      else {
        setTypedChange(null);
        setInput(typedChange.text);
      }
    });
  }, [typedChange, isChatBusy, messages, currentSessionId, pendingQuestions]);

  const handleSend = async () => {
    // Over the host's absolute limit the send would be refused with 413: the composer says so and the send is held.
    const overLimit = maxInputCharacters !== null && input.length > maxInputCharacters;
    // With a call waiting for approval, what is typed declines it and says what to change. It never approves.
    const adjusted = pendingQuestions.length === 0 ? findAdjustableApproval(messages) : null;
    if (adjusted) {
      const reason = input.trim();
      if (!reason || reason.length > MAX_ADJUSTMENT_CHARACTERS || isThrottled || replacingRef.current) return;
      replacingRef.current = true;
      try {
        await handleToolApproval(adjusted.message, adjusted.tool, false, { reason });
        // A yes is shown with why it approved nothing, and is not sent on; anything else is a change to ask for.
        if (isApprovalText(reason)) {
          setMessages((current) => [...current, {
            id: `${Date.now()}-declined`, role: 'user', content: reason, createdAt: new Date().toISOString(), declinedRequest: true,
          }]);
        } else {
          const before = messages.slice(0, messages.findIndex((message) => message.id === adjusted.message.id));
          const request = [...before].reverse().find((message) => message.role === 'user' && !message.declinedRequest)?.content ?? '';
          setTypedChange({
            sessionId: currentSessionId, toolId: adjusted.tool.id, text: reason,
            toolName: adjusted.tool.toolName, arguments: adjusted.tool.arguments,
            adjusts: (adjusted.tool.runId || adjusted.message.runId)
              ? { runId: (adjusted.tool.runId || adjusted.message.runId)!, toolCallId: adjusted.tool.toolCallId || adjusted.tool.id }
              : undefined,
            request: request.slice(0, MAX_ADJUSTMENT_CHARACTERS),
          });
        }
        setInput('');
      } catch (adjustError) {
        // The text stays in the composer; the run state already says the decision was not recorded.
        console.error(adjustError);
      } finally {
        replacingRef.current = false;
      }
      return;
    }
    if ((!input.trim() && attachments.length === 0 && images.length === 0) || isChatBusy || isThrottled || overLimit) return;
    if (replacingRef.current) return;
    if (editing && editing.sessionId === currentSessionId) {
      const edited = messages.find((message) => message.id === editing.messageId);
      if (edited && !(await discardFrom(edited))) return;
      setEditing(null);
    }
    await sendMessage(input, attachments, images, false, voiceDraft ?? undefined);
  };

  // A recording sent without review. Returns false when it has to wait in the message box instead.
  const handleSendVoice = async (text: string, note: VoiceNote): Promise<boolean> => {
    const overLimit = maxInputCharacters !== null && text.length > maxInputCharacters;
    if (isChatBusy || isThrottled || overLimit || editing || input.trim() || attachments.length || images.length) return false;
    if (!(await sendMessage(text, [], [], true, note))) {
      setInput(text);
      setVoiceDraft(note);
    }
    return true;
  };

  // What was said in conversation mode goes at once, leaving the draft in the composer alone. Returns the run that answers it.
  const handleSpokenTurn = async (text: string, origin: number): Promise<string | null> => {
    let runId: string | null = null;
    await sendMessage(text, [], [], true, { origin }, (started) => { runId = started; });
    return runId;
  };

  // Removes the turn of a question and everything after it, on the server and then on the screen. A turn sent from this screen
  // is named by its run; a stored message without one by its id.
  const discardFrom = async (question: ChatMessage): Promise<boolean> => {
    if (!currentSessionId) return false;
    replacingRef.current = true;
    try {
      const response = await apiFetch(`/api/lari/Sessions/${currentSessionId}/history/discard`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(question.runId ? { runId: question.runId } : { messageId: question.id }),
      });
      if (!response.ok) {
        setHistoryError(response.status === 409
          ? t('The conversation is still answering, so the message could not be replaced. Try again when it ends.')
          : t('The message could not be replaced. Reload the conversation and try again.'));
        if (response.status === 409) void syncActiveRun(currentSessionId, true);
        return false;
      }
    } catch (discardError) {
      console.error(discardError);
      setHistoryError(t('The message could not be replaced. Check the connection and try again.'));
      return false;
    } finally {
      replacingRef.current = false;
    }
    setMessages((current) => {
      const index = current.findIndex((message) => message.id === question.id);
      return index < 0 ? current : current.slice(0, index);
    });
    return true;
  };

  // From the history a message the host saved as a file holds only its preview; sending it again must send what the user wrote.
  const readQuestionText = async (question: ChatMessage): Promise<string | null> => {
    if (!question.largeInput?.fileId || question.largeInput.local) return question.content;
    try {
      return (await loadLargeInputText(question.largeInput.fileId)).text;
    } catch (loadError) {
      setHistoryError(loadError instanceof LargeInputExpiredError
        ? t('The original message is no longer available, so it cannot be sent again. Paste it again.')
        : t('The original message could not be loaded to try again.'));
      return null;
    }
  };

  // The last answer is asked for again: its turn is discarded and the same question is sent. The draft in the composer stays.
  const handleAskAgain = async (answer: ChatMessage) => {
    if (isChatBusy || isThrottled || replacingRef.current) return;
    const question = messages
      .slice(0, Math.max(messages.findIndex((message) => message.id === answer.id), 0))
      .reverse()
      .find((message) => message.role === 'user');
    if (!question) return;
    // Read before the discard, which also removes the file a long message was saved as.
    const text = await readQuestionText(question);
    if (text === null || !(await discardFrom(question))) return;
    setEditing(null);
    const sent = await sendMessage(text, question.attachments ?? [], question.images ?? [], true, question.voice);
    // The question is no longer stored, so a send that failed leaves it in the composer instead of losing it.
    if (!sent && input.trim() === '' && attachments.length === 0 && images.length === 0) {
      setInput(text);
      setAttachments([...(question.attachments ?? [])]);
      setImages([...(question.images ?? [])]);
      setVoiceDraft(question.voice ?? null);
    }
  };

  // A message already sent comes back to the composer with its files, to be changed. Nothing is removed until it is sent.
  const handleEditMessage = async (sent: ChatMessage) => {
    if (isChatBusy || !currentSessionId) return;
    const hasDraft = input.trim() !== '' || attachments.length > 0 || images.length > 0;
    if (hasDraft && !(await confirm(t('Replace the message you are writing with this one?'), { title: t('Replace your draft') }))) return;
    const text = await readQuestionText(sent);
    if (text === null) return;
    setEditing({ sessionId: currentSessionId, messageId: sent.id });
    setInput(text);
    setAttachments([...(sent.attachments ?? [])]);
    setImages([...(sent.images ?? [])]);
    setVoiceDraft(sent.voice ?? null);
    document.getElementById('composer-input')?.focus();
  };

  const handleCancelEdit = () => {
    setEditing(null);
    setInput('');
    setAttachments([]);
    setImages([]);
    setVoiceDraft(null);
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

    const text = await readQuestionText(question);
    if (text === null) return;

    setMessages((current) => current.filter(
      (message) => message.id !== failedMessage.id && message.id !== question.id));
    await sendMessage(text, question.attachments ?? [], question.images ?? [], true, question.voice);
  };

  // Asks again for what a typed yes had cancelled: the request that led to the waiting call, as a new message.
  const handleRedoRequest = async (refusal: ChatMessage) => {
    if (isChatBusy || isThrottled) return;
    if (refusal.redoText) {
      await sendMessage(refusal.redoText, [], [], true);
      return;
    }
    const question = messages
      .slice(0, Math.max(messages.findIndex((message) => message.id === refusal.id), 0))
      .reverse()
      .find((message) => message.role === 'user' && !message.declinedRequest);
    if (!question) return;
    const text = await readQuestionText(question);
    if (text === null) return;
    await sendMessage(text, question.attachments ?? [], question.images ?? [], true, question.voice);
  };

  // The answer stopped part-way and its text was saved: asks the model to carry on. The failed turn stays on screen.
  const handleContinueInterruptedRun = async () => {
    if (isChatBusy || isThrottled) return;
    await sendMessage(t('Continue your previous answer from where it stopped.'), [], [], true);
  };

  // The full original of a message the host saved as a file (the history only carries its preview).
  const loadLargeInputText = async (fileId: string): Promise<LoadedLargeInput> => {
    if (!currentSessionId) throw new Error(t('No conversation is open.'));
    const response = await apiFetch(
      `/api/lari/Sessions/${currentSessionId}/large-inputs/${encodeURIComponent(fileId)}`
    );
    // The retention removed the saved file: not an error to retry, the message says so.
    if (response.status === 404) throw new LargeInputExpiredError();
    if (!response.ok) throw new Error(t('The message could not be loaded ({status}).', { status: response.status }));
    const body = await response.json() as { text?: string; modifiedSinceSent?: boolean };
    return { text: body.text ?? '', modifiedSinceSent: body.modifiedSinceSent === true };
  };

  const sendMessage = async (
    draftInput: string,
    draftAttachments: FileContent[],
    draftImages: ChatImageAttachment[],
    isRetry: boolean,
    voice?: VoiceNote,
    onStarted?: (runId: string) => void,
    adjusts?: { runId: string; toolCallId: string }
  ): Promise<boolean> => {
    const normalizedInput = draftInput.trim();
    const userMessage: ChatMessage = {
      id: Date.now().toString(),
      role: 'user',
      content: normalizedInput,
      createdAt: new Date().toISOString(),
      attachments: [...draftAttachments],
      ...(draftImages.length ? { images: [...draftImages] } : {}),
      ...(voice ? { voice } : {}),
    };

    setMessages((current) => [...current, userMessage]);
    if (!isRetry) {
      setInput('');
      setAttachments([]);
      setImages([]);
      setVoiceDraft(null);
    }

    jumpToEndRef.current = false;
    sendCountRef.current += 1;
    historySettledRef.current = true;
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
          allowsUserQuestions: true,
          fileContents: userMessage.attachments,
          ...(draftImages.length ? { mediaIds: draftImages.map((image) => image.mediaId) } : {}),
          sessionId: currentSessionId,
          ...(adjusts ? { adjusts } : {}),
          ...(voice ? { inputOrigin: voice.origin ?? 1 } : {}),
          ...(voice?.audioMediaId ? { voiceAudioId: voice.audioMediaId } : {}),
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
      onStarted?.(run.runId);
      void closeSupersededQuestions(pendingQuestions);
      const runSessionId = run.sessionId || currentSessionId;
      if (runSessionId) setAgentUsedBySession((current) => ({ ...current, [runSessionId]: selectedAgentId }));
      if (typeof run.inlineInputCharacters === 'number') setInlineThreshold(run.inlineInputCharacters);
      setMessages((current) =>
        current.map((message) => {
          if (message.id === assistantId) return { ...message, runId: run.runId };
          if (message.id === userMessage.id) {
            return { ...message, runId: run.runId, ...(run.largeInput ? { largeInput: largeInputFromRun(run.largeInput) } : {}) };
          }
          return message;
        })
      );
      if (!currentSessionId && run.sessionId) {
        setCurrentSessionId(run.sessionId);
        await fetchSessions();
      }
      return true;
    } catch (runError) {
      console.error(runError);
      activeAssistantIdRef.current = null;
      setMessages((current) =>
        current.filter((message) => message.id !== userMessage.id && message.id !== assistantId));
      if (!isRetry) {
        setInput(draftInput);
        setAttachments(draftAttachments);
        setImages(draftImages);
        setVoiceDraft(voice ?? null);
      }
      // Another screen (or a run still going after a reload) holds the conversation: show it here.
      if ((runError as { code?: string }).code === 'conversation_busy' && currentSessionId) {
        void syncActiveRun(currentSessionId, true);
      }
      return false;
    }
  };

  const settleQuestion = (
    messageId: string,
    timelineToolCallId: string,
    status: UserQuestionStatus,
    answers?: UserQuestionAnswer[],
  ) => {
    setMessages((current) => current.map((message) => (
      message.id === messageId ? settleUserQuestion(message, timelineToolCallId, status, answers) : message)));
  };

  // A new message makes the server end a run that waits for an answer, and this screen no longer follows that run. What
  // happened to it (the question skipped, the run stopped) is read from its events, which can lag a moment behind.
  const closeSupersededQuestions = async (superseded: readonly PendingQuestion[]) => {
    for (const pending of superseded) {
      try {
        for (let attempt = 0; attempt < SUPERSEDED_EVENT_READS; attempt += 1) {
          if (attempt > 0) await new Promise((resolve) => window.setTimeout(resolve, SUPERSEDED_EVENT_RETRY_MS));
          const response = await apiFetch(`/api/lari/runs/${pending.rootRunId}/events?afterSequence=${pending.askedSequence}`);
          if (!response.ok) throw new Error(`The events request failed with status ${response.status}.`);
          const events = (await response.json() as unknown[]).flatMap((payload) => normalizeAgentRunEvent(payload) ?? []);
          events.forEach(handleRunEvent);
          if (events.some((event) => event.type === AgentRunEventType.RunCancelled && !event.sourceRunId)) break;
        }
      } catch (eventsError) {
        console.error(eventsError);
      }
      // The server skips the question before it accepts the new message, so the card never stays open.
      settleQuestion(pending.messageId, pending.timelineToolCallId, 'dismissed');
    }
  };

  const handleQuestionResponse = async (
    message: ChatMessage,
    item: ChatTimelineItem,
    answers: UserQuestionAnswer[] | null,
  ) => {
    const question = item.question!;
    const rootRunId = message.runId || question.runId;
    activeAssistantIdRef.current = message.id;
    await respondToQuestion(question.runId, question.toolCallId, answers, {
      runId: rootRunId,
      afterSequence: question.askedSequence,
      onEvent: handleRunEvent,
    });
    settleQuestion(message.id, item.toolCallId!, answers ? 'answered' : 'dismissed', answers ?? undefined);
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
    approved: boolean,
    values?: ApprovalValues
  ) => {
    const runId = tool.runId || message.runId;
    const toolCallId = tool.toolCallId || tool.id;
    if (!runId) return;

    // A delegated agent's call is decided on its own run, but the conversation goes on in the message's (root) run.
    await approveTool(runId, toolCallId, approved, handleRunEvent, values, message.runId || runId);
  };

  return {
    handleSend, handleSendVoice, handleSpokenTurn, handleRetryFailedRun, handleContinueInterruptedRun, loadLargeInputText, handleQuestionResponse,
    handleCancelRun, handleToolApproval, handleRedoRequest, handleAskAgain, handleEditMessage, handleCancelEdit,
  };
}
