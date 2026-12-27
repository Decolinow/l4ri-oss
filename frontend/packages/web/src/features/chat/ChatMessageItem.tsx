import React from 'react';
import { Dropdown } from 'antd';
import { Activity, PencilLine, MoreHorizontal, RotateCcw, Sparkles, ThumbsDown, ThumbsUp } from 'lucide-react';
import type { ApprovalValues, ChatAgent, ChatMessage, ChatTimelineItem, ToolCall, UserQuestionAnswer } from '../../types/chat';
import type { ChatDisplayMode } from '../../app/preferences/userPreferences';
import { LariAlert } from '../../design-system/components';
import { useFormatters } from '../../hooks/useFormatters';
import { getInitials } from '../../utils/formatting';
import { mergeAdjacentTimelineText } from './runEventReducer';
import { findAskingRunIds, findGroupsAwaitingAnswer, findRunWait } from './runWaiting';
import { AgentActionGroupView, formatToolAnnotation, groupTimelineActions } from './AgentActionGroupView';
import { HomeAccessHint } from './HomeAccessHint';
import { AgentActivityView } from './AgentActivityView';
import { useFrontendHost } from '../../app/frontend/frontendHostContext';
import { BackgroundJobCard } from './BackgroundJobCard';
import { ChatMessageActions } from './ChatMessageActions';
import { CopyAnswerButton } from './CopyAnswerButton';
import { DelegationView } from './DelegationView';
import { findNestedPendingTools } from './pendingDecisions';
import { FilePreview } from './FilePreview';
import { ImageChip } from './ImageChip';
import { LariChatMessage } from './LariChatMessage';
import { MarkdownContent } from './MarkdownContent';
import { PlanChatCard, planIdsOf } from './PlanChatCard';
import { RagSourcesView } from './RagSourcesView';
import { ThinkingView } from './ThinkingView';
import { ToolCallView } from './ToolCallView';
import { UserMessageText } from './UserMessageText';
import { UserQuestionCard } from './UserQuestionCard';
import { ChatMediaItem } from './media';
import { ListenButton } from './voice/ListenButton';
import { VoiceMessagePlayer } from './voice/VoiceMessagePlayer';
import type { LoadedLargeInput } from './longInput';
import { t } from '../../i18n';
import './messageToolbar.css';
import { getLanguage } from '../../i18n';
import { guardrailChatText } from '../../utils/guardrailMessage';
import { agentDisplayName } from '../../utils/agentName';

const isFailureText = (message: ChatMessage, text: string | undefined) =>
  message.status === 'failed' && !!text && text === message.failureReason;

export interface ChatMessageItemProps {
  message: ChatMessage;
  isRunning: boolean;
  /** The message the run in progress is writing, if a run is in progress. */
  runningMessageId: string | undefined;
  isLastMessage: boolean;
  /** Nothing holds the conversation, so a new message may be sent now. */
  canAct: boolean;
  chatDisplayMode: ChatDisplayMode;
  userName: string | undefined;
  chatAgents: ChatAgent[];
  selectedAgentId: string;
  sessionId: string | null;
  inlineThreshold: number;
  apiFetch: (path: string, init?: RequestInit) => Promise<Response>;
  loadFullText: (fileId: string) => Promise<LoadedLargeInput>;
  onOpenRun?: (runId: string) => void;
  onOpenPlan?: (planId: string) => void;
  onRate: (runId: string, previous: 'up' | 'down' | null, rating: 'up' | 'down') => void;
  onApproveTool: (message: ChatMessage, tool: ToolCall, approved: boolean, values?: ApprovalValues) => Promise<void>;
  onAnswerQuestion: (message: ChatMessage, item: ChatTimelineItem, answers: UserQuestionAnswer[] | null) => Promise<void>;
  onContinue: () => void;
  onRetry: (failedMessage: ChatMessage) => void;
  /** Asks again for what a typed message had cancelled. */
  onRedoRequest?: (refusal: ChatMessage) => void;
  /** Opens the screen where a reached spending ceiling is changed, when the host has one. */
  onOpenSpendCeiling?: () => void;
  onAskAgain: (answer: ChatMessage) => void;
  onEdit: (sentMessage: ChatMessage) => void;
}

/**
 * One message of the conversation: who wrote it, the work of the agent in order, and what went wrong. Memoized: while an answer
 * streams only its own message changes, so the caller passes functions that keep their identity between renders.
 */
export const ChatMessageItem = React.memo(function ChatMessageItem({
  message,
  isRunning,
  runningMessageId,
  isLastMessage,
  canAct,
  chatDisplayMode,
  userName,
  chatAgents,
  selectedAgentId,
  sessionId,
  inlineThreshold,
  apiFetch,
  loadFullText,
  onOpenRun,
  onOpenPlan,
  onRate,
  onApproveTool,
  onAnswerQuestion,
  onContinue,
  onRetry,
  onRedoRequest,
  onOpenSpendCeiling,
  onAskAgain,
  onEdit,
}: ChatMessageItemProps) {
  const { registry, context } = useFrontendHost();
  // A host module that rates answers takes the place of the chat's own buttons, so an answer is rated in one place only.
  const ratedByModule = registry?.getChatMessageActions(context).some((action) => action.replacesAnswerRating) ?? false;
  const { formatTime } = useFormatters();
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
  // A run that only answered has nothing to report: its finished lifecycle card is left out, and so is a failed one that
  // only repeats the reason the failure notice gives.
  const didWork = timeline?.some((item) => item.kind === 'tool' || item.kind === 'delegation' || item.kind === 'job');
  const shownTimeline = didWork ? timeline : timeline?.filter((item) => !(item.kind === 'activity' && (item.status === 'completed' || isFailureText(message, item.content))));
  const displayTimeline = shownTimeline
    ? chatDisplayMode === 'default'
      ? groupTimelineActions(shownTimeline)
      : shownTimeline.map((item) => ({ kind: 'timeline-item' as const, item }))
    : null;
  const decisions = findNestedPendingTools(displayTimeline ?? [], toolCalls);
  const askingRunIds = findAskingRunIds(timeline ?? []);
  const runWait = findRunWait(toolCalls, askingRunIds);
  const groupsAwaitingAnswer = findGroupsAwaitingAnswer(displayTimeline ?? []);
  const isLiveMessage = isRunning && message.id === runningMessageId;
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
        || lastTimelineTool?.status === 'pending_approval'))
    || (lastTimelineItem?.kind === 'question'
      && lastTimelineItem.question?.status === 'pending');
  const showResponsePlaceholder = message.role === 'assistant'
    && isRunning
    && !message.content
    && !hasActiveActivity;

  const voiceNote = message.role === 'user' ? message.voice : undefined;

  // A model that asks for a protected action often says nothing first: the answer then has to say why it stopped.
  const showApprovalPause = message.role === 'assistant'
    && runWait === 'pending_approval'
    // The card says what waits and that nothing runs; the note is only for a pause with no card to show.
    && !message.toolCalls?.some((tool) => tool.status === 'pending_approval')
    && !message.content
    && !timeline?.some((item) => item.kind === 'content' && item.content);

  return (
    <LariChatMessage
      role={message.role}
      avatar={message.role === 'user'
        ? getInitials(userName)
        : <Sparkles size={16} />}
    >
        <div className="message__meta">
          <strong>
            {message.role === 'user'
              ? t('You')
              : agentDisplayName(message.agentName
                || (selectedAgentId === 'automatic'
                ? chatAgents.find((agent) => agent.isDefault)?.name || t('Default Agent')
                : chatAgents.find((agent) => agent.id === selectedAgentId)?.name || t('Agent')))}
          </strong>
          <span>
            {formatTime(message.createdAt)
              || (message.role === 'assistant' && isRunning
                ? t('Responding…')
                : t('Now'))}
          </span>
          {message.role === 'user' && canAct && (
          <button
            type="button"
            className="icon-button icon-button--tiny"
            aria-label={t('Edit message')}
            title={t('Edit message')}
            onClick={() => onEdit(message)}
          >
            <PencilLine size={13} aria-hidden />
          </button>
        )}
        </div>

        <HomeAccessHint toolCalls={toolCalls} />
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
                    answering={isRunning
                      && message.id === runningMessageId
                      && index < displayTimeline.length - 1
                      && displayTimeline.slice(index + 1).every((later) => later.kind === 'timeline-item' && later.item.kind === 'content')}
                    toolCalls={toolCalls}
                    onApproveTool={(tool, approved, values) => onApproveTool(message, tool, approved, values)}
                    isLive={isLiveMessage}
                    awaitingAnswer={groupsAwaitingAnswer.has(entry.id)}
                    askingRunIds={askingRunIds}
                    runWait={runWait}
                    decisionElsewhere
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
                    <MarkdownContent markdown={guardrailChatText(item.content, getLanguage())} />
                    {isStreamingAnswer && (
                      <span className="streaming-cursor" aria-hidden="true" />
                    )}
                  </div>
                );
              }

              if (item.kind === 'media') {
                return item.media ? <ChatMediaItem key={item.id} part={item.media} /> : null;
              }

              if (item.kind === 'notice') {
                return <p key={item.id} className="chat-notice" role="note">{item.content}</p>;
              }

              if (item.kind === 'job') {
                return <BackgroundJobCard key={item.id} item={item} />;
              }

              if (item.kind === 'question') {
                return item.question ? (
                  <UserQuestionCard
                    key={item.id}
                    question={item.question}
                    onRespond={(answers) => onAnswerQuestion(message, item, answers)}
                  />
                ) : null;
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
                    runWait={runWait}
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
                    onApproveTool={(tool, approved, values) =>
                      onApproveTool(message, tool, approved, values)}
                    askingRunIds={askingRunIds}
                    decisionElsewhere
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
                    onApprove={(approved, values) =>
                      onApproveTool(message, tool, approved, values)}
                  />
                </div>
              ) : null;
            })}

            {showResponsePlaceholder && (
              <div className="response-placeholder" role="status" aria-label={t('Preparing response')}>
                <span className="response-placeholder__dots thinking-dots" aria-hidden="true">
                  <span />
                  <span />
                  <span />
                </span>
                <span>{t('Preparing response')}</span>
              </div>
            )}

            {/* One card per plan asked for in this message, outside the timeline so a folded group of calls never hides it. */}
            {planIdsOf(toolCalls).map((planId) => <PlanChatCard key={planId} planId={planId} onOpenPlan={onOpenPlan} />)}

            {!!message.ragSources?.length && (
              <RagSourcesView sources={message.ragSources} fetcher={apiFetch} />
            )}
          </div>
        ) : (
          <>
            <div className={message.role === 'assistant'
              ? 'message__bubble message__bubble--answer'
              : 'message__bubble'}>
              {message.content && !isFailureText(message, message.content) ? (
                message.role === 'user'
                  ? <UserMessageText message={message} loadFullText={loadFullText} inlineThreshold={inlineThreshold} />
                  : <MarkdownContent markdown={guardrailChatText(message.content, getLanguage())} />
              ) : showResponsePlaceholder ? (
                <div className="response-placeholder" role="status" aria-label={t('Preparing response')}>
                  <span className="response-placeholder__dots thinking-dots" aria-hidden="true">
                    <span />
                    <span />
                    <span />
                  </span>
                  <span>{t('Preparing response')}</span>
                </div>
              ) : null}

              {!!message.attachments?.length && (
                <div className="message__attachments">
                  {message.attachments.map((file, index) => (
                    <FilePreview key={`${file.fileName}-${index}`} file={file} />
                  ))}
                </div>
              )}

              {!!message.images?.length && (
                <div className="message__attachments">
                  {message.images.map((image) => (
                    <ImageChip key={image.mediaId} image={image} />
                  ))}
                </div>
              )}

              {message.timeline?.map((item) => (item.kind === 'media' && item.media
                ? <ChatMediaItem key={item.id} part={item.media} />
                : null))}

              {!!message.ragSources?.length && (
                <RagSourcesView sources={message.ragSources} fetcher={apiFetch} />
              )}
            </div>

            {!!toolCalls.length && (
              <div className="message__tools">
                {toolCalls.map((tool) => (
                  <ToolCallView
                    key={tool.id}
                    tool={tool}
                    onApprove={(approved, values) =>
                      onApproveTool(message, tool, approved, values)}
                  />
                ))}
              </div>
            )}
          </>
        )}

        {voiceNote && <VoiceMessagePlayer note={voiceNote} apiFetch={apiFetch} />}

        {showApprovalPause && (
          <p className="chat-notice" role="note">{t('I am waiting for your approval before I continue.')}</p>
        )}

        {decisions.map((tool) => (
          <ToolCallView
            key={tool.id}
            decision
            tool={tool}
            displayLabel={formatToolAnnotation(tool.annotation, tool.arguments, tool.annotationText)}
            onApprove={(approved, values) => onApproveTool(message, tool, approved, values)}
          />
        ))}

        {message.role === 'assistant' && message.status === 'failed' && message.id !== runningMessageId && (
          <LariAlert
            className="message__failure"
            action={message.spendCeilingReached
              // Sending the same request again fails the same way: the way on is the ceiling.
              ? (onOpenSpendCeiling ? { label: t('See the brand ceiling'), onClick: onOpenSpendCeiling } : undefined)
              : isLastMessage && canAct
              ? (message.canContinue
                ? { label: t('Continue'), onClick: onContinue }
                : { label: t('Retry'), onClick: () => onRetry(message) })
              : undefined}
          >
            {/* A reached ceiling is a rule doing its job, not a failure: the reason says it all. */}
            {!message.spendCeilingReached && <><strong>{t('The run failed.')}</strong>{' '}</>}
            {message.failureReason}
            {message.spendCeilingReached && !onOpenSpendCeiling && <> {t('Ask an administrator to raise the ceiling.')}</>}
          </LariAlert>
        )}
        {message.role === 'assistant' && message.cutOff && message.id !== runningMessageId && (
          <LariAlert className="message__failure" tone="warning">
            {t('This answer is incomplete: the model reached its length limit. Ask it to continue.')}
          </LariAlert>
        )}
        {message.role === 'assistant' && message.delegateCutOff && !message.cutOff && message.id !== runningMessageId && (
          <LariAlert className="message__failure" tone="warning">
            {t('This answer may be incomplete: an agent it delegated to reached its length limit.')}
          </LariAlert>
        )}
        {message.declinedRequest && (
          <div className="chat-notice" role="note">
            <p>{message.adjustmentFailed
              ? t('I could not apply the change “{text}”; the previous request was cancelled.', { text: message.content })
              : t('You wrote “{text}”. A message never approves: the request was cancelled and nothing was run.', { text: message.content })}</p>
            {canAct && onRedoRequest && <button type="button" className="button button--ghost" onClick={() => onRedoRequest(message)}>{t('Redo the request')}</button>}
          </div>
        )}
        <div className="message__toolbar">
        {message.role === 'assistant' && message.id !== runningMessageId && message.status !== 'failed' && message.content && (
          <ListenButton messageId={message.id} text={guardrailChatText(message.content, getLanguage())} />
        )}
        {message.role === 'assistant' && isLastMessage && canAct && !isRunning && message.status !== 'failed' && message.content && (
          <button type="button" className="icon-button message__tool" aria-label={t('Ask again')} title={t('Ask again')} onClick={() => onAskAgain(message)}>
            <RotateCcw size={15} aria-hidden />
          </button>
        )}
        {message.role === 'assistant' && message.id !== runningMessageId && message.status !== 'failed' && message.content && (
          <CopyAnswerButton text={guardrailChatText(message.content, getLanguage())} />
        )}
        {!ratedByModule && message.role === 'assistant' && message.runId && !isRunning && message.content
          && sessionId && message.id !== runningMessageId && (
          <span className="message__feedback" role="group" aria-label={t('Rate this answer')}>
            {(['up', 'down'] as const).map((rating) => (
              <button
                key={rating}
                type="button"
                className="icon-button message__tool"
                aria-label={rating === 'up' ? t('Good answer') : t('Bad answer')}
                aria-pressed={message.feedback === rating}
                onClick={() => void onRate(message.runId!, message.feedback ?? null, rating)}
              >
                {rating === 'up' ? <ThumbsUp size={15} aria-hidden /> : <ThumbsDown size={15} aria-hidden />}
              </button>
            ))}
          </span>
        )}
        {message.role === 'assistant' && message.runId && !isRunning && (
          <Dropdown
            trigger={['click']}
            menu={{
              items: [{ key: 'trace', label: t('View trace'), icon: <Activity size={14} /> }],
              onClick: () => onOpenRun?.(message.runId!),
            }}
          >
            <button type="button" className="icon-button message__tool" aria-label={t('More actions')} aria-haspopup="menu">
              <MoreHorizontal size={15} aria-hidden />
            </button>
          </Dropdown>
        )}
        {message.id !== runningMessageId && message.content && (
          <ChatMessageActions message={message} sessionId={sessionId} />
        )}
        </div>
    </LariChatMessage>
  );
});
