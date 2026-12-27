import React, { useState } from 'react';
import { Flex, Typography } from 'antd';
import { ChatMediaItem } from '../chat/media';
import { MarkdownContent } from '../chat/MarkdownContent';
import type { MediaKind, MediaPart } from '../../types';
import { t } from '../../i18n';
import type { PlanArtifact, PlanTask } from './plansApi';

function mediaPart(artifact: PlanArtifact): MediaPart {
  const type = artifact.mediaType ?? '';
  const kind = (type.startsWith('image/') ? 'image' : type.startsWith('video/') ? 'video' : type.startsWith('audio/') ? 'audio' : 'file') as MediaKind;
  // The access request is what says whether the file expired, so no date is assumed here.
  return {
    mediaId: artifact.id, kind, contentType: type, sizeBytes: 0, fileName: artifact.name ?? undefined,
    expiresAt: '9999-12-31T00:00:00Z', state: 'available',
  };
}

/** Everything a task delivered: the whole text, and the media with its player. */
export function PlanOutputs({ task }: { task: PlanTask }) {
  const outputs = task.outputs;
  if (!outputs) return null;
  return (
    <Flex vertical gap="small" className="lari-plan-outputs">
      <Typography.Text strong>{t('What it delivered')}</Typography.Text>
      {outputs.summary && <MarkdownContent markdown={outputs.summary} />}
      {(outputs.artifacts ?? []).map((artifact) => (artifact.kind === 'Media'
        ? <ChatMediaItem key={artifact.id} part={mediaPart(artifact)} />
        : (
          <Typography.Text key={artifact.id}>
            {artifact.kind === 'File' ? t('File') : t('Record')}: {artifact.name ?? t('Unnamed')}
          </Typography.Text>
        )))}
    </Flex>
  );
}
