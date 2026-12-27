import React, { useEffect, useState, type ReactNode } from 'react';
import { ArrowDown, Loader2, Paperclip, Send, Square } from 'lucide-react';
import type { SendMode } from '../../app/preferences/userPreferences';
import { LariAlert } from '../../design-system/components';
import { useFormatters } from '../../hooks/useFormatters';
import { AgentSwitchNotice } from './AgentSwitchNotice';
import { ComposerInput } from './ComposerInput';
import { FilePreview } from './FilePreview';
import { ImageChip } from './ImageChip';
import { approximateTokens, counterStartsAt } from './longInput';
import type { useChatAttachments } from './useChatAttachments';
import { t } from '../../i18n';
import './composer.css';

/** Set once the names of the composer's buttons have been shown on this device. */
const LABELS_SEEN_KEY = 'lari.chat.composerLabelsSeen';

const labelsNotYetSeen = (): boolean => {
  try {
    return !window.localStorage.getItem(LABELS_SEEN_KEY);
  } catch {
    return false;
  }
};

/** The message box at the foot of the chat, with what will be sent with it and the controls of the send. */
export function ChatComposer({
  showScrollToLatest,
  onScrollToLatest,
  attachmentState,
  agentSwitch,
  agentPicker,
  onKeepCurrentAgent,
  input,
  isEditing,
  onCancelEdit,
  onInputChange,
  onSend,
  onCancelRun,
  isRunning,
  isCancelling,
  isChatBusy,
  isAdjusting = false,
  pendingApprovals = 0,
  hasPendingQuestion,
  throttledSecondsRemaining,
  inlineThreshold,
  maxInputCharacters,
  sendMode,
  voiceButton,
  voicePanel,
  spendNotice,
}: {
  showScrollToLatest: boolean;
  onScrollToLatest: () => void;
  attachmentState: ReturnType<typeof useChatAttachments>;
  /** Present when the chosen agent is not the one the conversation has been with. */
  agentSwitch: { from: string; to: string } | null;
  agentPicker: ReactNode;
  onKeepCurrentAgent: () => void;
  input: string;
  /** The composer holds a sent message to be changed. */
  isEditing: boolean;
  onCancelEdit: () => void;
  onInputChange: (value: string) => void;
  onSend: () => void;
  onCancelRun: () => void;
  isRunning: boolean;
  isCancelling: boolean;
  isChatBusy: boolean;
  /** One call waits for approval: what is typed declines it and asks for a change. */
  isAdjusting?: boolean;
  /** How many calls wait for a decision. */
  pendingApprovals?: number;
  hasPendingQuestion: boolean;
  /** Seconds left of a rate limit, or null when messages may be sent. */
  throttledSecondsRemaining: number | null;
  /** Longer text than this is attached as a file. */
  inlineThreshold: number;
  maxInputCharacters: number | null;
  sendMode: SendMode;
  /** The microphone, on a server that offers voice. */
  voiceButton?: ReactNode;
  /** Recording, transcription and draft audio, above the message box. */
  voicePanel?: ReactNode;
  /** The warning of a spending limit that is close or reached. */
  spendNotice?: ReactNode;
}) {
  const { formatNumber } = useFormatters();
  const {
    attachments, setAttachments, images, imageUpload, isUploading, uploadError,
    uploadThrottledSecondsRemaining, isUploadThrottled, fileInputRef, handleFileUpload, uploadFiles, removeImage,
  } = attachmentState;
  const isThrottled = throttledSecondsRemaining !== null;
  // On a phone the names are shown the first time only; a wide screen always shows them.
  const [showFirstLabels] = useState(labelsNotYetSeen);
  useEffect(() => {
    try {
      window.localStorage.setItem(LABELS_SEEN_KEY, '1');
    } catch {
      // A blocked storage only means the names are shown again.
    }
  }, []);
  // The counter only shows for long text; the note that the text becomes a file follows the host's inline limit.
  const showComposerCounter = input.length >= counterStartsAt(inlineThreshold);
  const composerWillAttachFile = input.length > inlineThreshold;
  // Over the host's absolute limit the send would be refused with 413, so the composer says so and holds the send.
  const composerOverLimit = maxInputCharacters !== null && input.length > maxInputCharacters;
  const composerDescribedBy = ['composer-help', showComposerCounter ? 'composer-counter' : '', composerWillAttachFile ? 'composer-notice' : '']
    .filter(Boolean)
    .join(' ');
  const isHeld = (isChatBusy && !isAdjusting) || isThrottled;
  // While a decision waits there is one button: send once something is written to adjust, else stop the run that waits.
  const waitsForDecision = pendingApprovals > 0 && !hasPendingQuestion;
  const sendsAdjustment = isAdjusting && !!input.trim();
  const showStop = isRunning && !(waitsForDecision && sendsAdjustment);
  const showSend = waitsForDecision ? !showStop : !isRunning || hasPendingQuestion || isAdjusting;
  return (
    <footer className={showFirstLabels ? 'composer-dock composer-dock--labels-first' : 'composer-dock'}>
      {showScrollToLatest && (
        <button
          type="button"
          className="scroll-latest"
          onClick={onScrollToLatest}
          aria-label={t('Scroll to latest message')}
        >
          <ArrowDown size={15} />
          <span>{t('Latest')}</span>
        </button>
      )}
      <div className="composer-wrap">
        {/* Here and not after the messages: on an empty conversation their end is hidden behind the composer. */}
        {spendNotice}

        {isUploadThrottled && (
          <LariAlert className="error-banner composer-alert" tone="warning">
            {t('Too many uploads sent recently. You can attach another file in {seconds}s.', { seconds: uploadThrottledSecondsRemaining ?? 0 })}
          </LariAlert>
        )}

        {uploadError && !isUploadThrottled && (
          <LariAlert className="error-banner composer-alert">{uploadError}</LariAlert>
        )}

        {isEditing && (
          <LariAlert
            className="error-banner composer-alert"
            tone="warning"
            action={{ label: t('Cancel edit'), onClick: onCancelEdit }}
          >
            {t('Editing a sent message. Sending it replaces it and everything after it, and this cannot be undone.')}
          </LariAlert>
        )}

        {isAdjusting && (
          <p className="composer-note" id="composer-adjust" role="status">
            {t('Sending a message declines the waiting request and asks for the change. It never approves; approve on the card.')}
          </p>
        )}

        {waitsForDecision && !isAdjusting && (
          <p className="composer-note" role="status">
            {t('Decide each request above. Nothing runs until you decide, and a typed message never approves.')}
          </p>
        )}

        {(!!attachments.length || !!images.length) && (
          <div className="attachment-list">
            {images.map((image) => (
              <ImageChip key={image.mediaId} image={image} onRemove={() => removeImage(image)} />
            ))}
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

        {voicePanel}

        {agentSwitch && (
          <AgentSwitchNotice
            fromName={agentSwitch.from}
            toName={agentSwitch.to}
            isRunning={isRunning}
            isCancelling={isCancelling}
            onCancelRun={onCancelRun}
            onKeepCurrent={onKeepCurrentAgent}
          />
        )}

        <div className={isHeld ? 'composer composer--disabled' : 'composer'}>
          <ComposerInput
            id="composer-input"
            value={input}
            onValueChange={onInputChange}
            onSubmit={onSend}
            sendMode={sendMode}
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
                ? t('You can send another message in {seconds}s...', { seconds: throttledSecondsRemaining })
                : isAdjusting ? t('Write what to change...') : t('Ask Lari.AI anything...')
            }
            aria-label={t('Message')}
            aria-describedby={composerDescribedBy}
            disabled={isHeld}
          />

          {/* The live region is always mounted: a notice that is inserted already filled (a large paste) is not announced. */}
          <div className={showComposerCounter ? 'composer__status composer__status--visible' : 'composer__status'}>
            {showComposerCounter && (
              <span className="composer__counter" id="composer-counter">
                {t('{characters} characters · about {tokens} tokens', { characters: formatNumber(input.length), tokens: formatNumber(approximateTokens(input.length)) })}
                {!composerWillAttachFile && ` · ${t('over {limit} it is attached as a file', { limit: formatNumber(inlineThreshold) })}`}
              </span>
            )}
            <span className={composerOverLimit ? 'composer__notice composer__notice--error' : 'composer__notice'} id="composer-notice" role="status" aria-live="polite">
              {composerOverLimit
                ? t('This message is over the limit of {limit} characters and cannot be sent', { limit: formatNumber(maxInputCharacters ?? 0) })
                : composerWillAttachFile ? t('Long text is attached as a file for the agent') : ''}
            </span>
          </div>

          <div className="composer__toolbar">
            <div className="composer__actions">
              <input
                type="file"
                multiple
                hidden
                accept={`text/plain,text/csv,text/markdown,application/json,application/pdf,application/vnd.openxmlformats-officedocument.wordprocessingml.document,application/vnd.openxmlformats-officedocument.spreadsheetml.sheet,application/vnd.openxmlformats-officedocument.presentationml.presentation${imageUpload.enabled ? `,${imageUpload.contentTypes.join(',')}` : ''}`}
                aria-label={t('Attach files')}
                ref={fileInputRef}
                onChange={handleFileUpload}
              />
              <button
                type="button"
                className="icon-button attach-button"
                onClick={() => fileInputRef.current?.click()}
                disabled={isUploading || isChatBusy || isUploadThrottled}
                aria-label={isUploading ? t('Uploading files') : t('Attach files')}
                title={waitsForDecision ? t('Decide the request above or write the change') : isUploading ? t('Uploading files') : t('Attach files')}
              >
                {isUploading ? <Loader2 size={19} className="spin" /> : <Paperclip size={19} />}
                <span className="composer__label">{t('Attach')}</span>
              </button>
              {voiceButton}
              {agentPicker}
              <span className="composer__hint" id="composer-help">
                {sendMode === 'modifier'
                  ? t('Ctrl + Enter to send · Enter for a new line')
                  : t('Enter to send · Shift + Enter for a new line')}
              </span>
            </div>

            <div className="composer__submit">
            {showStop && (
              <button
                type="button"
                className="send-button send-button--stop"
                onClick={onCancelRun}
                disabled={isCancelling}
                aria-label={isCancelling ? t('Stopping run') : t('Cancel run')}
                title={isCancelling ? t('Stopping run…') : t('Cancel run')}
              >
                {isCancelling
                  ? <Loader2 size={16} className="spin" />
                  : <Square size={16} fill="currentColor" />}
              </button>
            )}
            {showSend && (
              <button
                type="button"
                className="send-button"
                onClick={onSend}
                disabled={(!input.trim() && (isAdjusting || (attachments.length === 0 && images.length === 0))) || isHeld || composerOverLimit}
                aria-label={t('Send message')}
              >
                <Send size={18} />
              </button>
            )}
            </div>
          </div>
        </div>
        <p className="composer-note">
          {t('Lari.AI can make mistakes. Review important information.')}
        </p>
      </div>
    </footer>
  );
}
