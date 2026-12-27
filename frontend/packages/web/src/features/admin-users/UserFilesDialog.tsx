import React, { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Flex, Popconfirm, Typography } from 'antd';
import { LariModal } from '../../design-system/components/LariModal';
import { useApiRequest } from '../../hooks/useApiRequest';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { t } from '../../i18n';
import { ApiRequestError } from '../../services/http/apiError';
import { formatBytes } from '../admin-status/storageFormat';

/** An item of `GET api/admin/media?userId=`: metadata only, the server never offers the content here. */
interface UserFile {
  mediaId: string;
  contentType: string;
  sizeBytes: number;
  createdAt: string;
  expiresAt: string;
  state: string;
}

const PATH = '/api/admin/media';

export const MANAGE_ALL_MEDIA = 'lari.media.manage_all';

function fileKind(contentType: string): string {
  if (contentType.startsWith('image/')) return t('Image');
  if (contentType.startsWith('video/')) return t('Video');
  if (contentType.startsWith('audio/')) return t('Audio');
  return t('Document');
}

/** The files of one person: what each is and when it goes away, and the deletion of one. Nothing here opens a file. */
export function UserFilesDialog({ userId, name, onClose }: { userId: string; name: string; onClose: () => void }) {
  const request = useApiRequest();
  const { formatDate } = useAdminFormatters();
  const [files, setFiles] = useState<UserFile[] | null>(null);
  const [failure, setFailure] = useState<string | null>(null);
  const [removed, setRemoved] = useState(false);
  const query = `userId=${encodeURIComponent(userId)}`;

  const load = useCallback(async () => {
    try {
      const body: unknown = await request(`${PATH}?${query}`);
      // Expired and deleted items stay listed by the server as records; they are no longer files.
      setFiles(Array.isArray(body) ? (body as UserFile[]).filter((file) => file.state === 'available') : []);
    } catch (error) {
      setFailure(error instanceof ApiRequestError && error.status === 404
        ? t('This server does not keep files per person.')
        : error instanceof Error ? error.message : t('Could not load the files.'));
    }
  }, [query, request]);

  useEffect(() => { void load(); }, [load]);

  const remove = async (file: UserFile) => {
    setFailure(null);
    setRemoved(false);
    try {
      await request(`${PATH}/${encodeURIComponent(file.mediaId)}?${query}`, { method: 'DELETE' });
      setRemoved(true);
    } catch (error) {
      // 404: already gone, which is what was asked.
      if (!(error instanceof ApiRequestError && error.status === 404)) {
        setFailure(error instanceof Error ? error.message : t('Could not delete the file.'));
        return;
      }
    }
    await load();
  };

  return (
    <LariModal title={t('Files of {name}', { name })} onClose={onClose}>
      <Flex vertical gap="middle">
        <Typography.Text type="secondary">{t('You can delete a file but not open it. Looking at this list and deleting are recorded.')}</Typography.Text>
        {removed && <Alert type="success" showIcon role="status" title={t('The file was deleted.')} />}
        {failure && <Alert type="error" showIcon role="alert" title={failure} />}
        {files !== null && files.length === 0 && <Typography.Text>{t('This person has no files.')}</Typography.Text>}
        {files === null && !failure && <Typography.Text type="secondary">{t('Loading…')}</Typography.Text>}
        {files?.map((file) => {
          const label = `${fileKind(file.contentType)} · ${formatDate(file.createdAt)}`;
          return (
            <Flex key={file.mediaId} justify="space-between" align="center" gap={8} wrap>
              <div>
                <Typography.Text>{label}</Typography.Text>
                <br />
                <Typography.Text type="secondary">
                  {`${formatBytes(file.sizeBytes)} · ${t('Expires {when}', { when: formatDate(file.expiresAt) })}`}
                </Typography.Text>
              </div>
              <Popconfirm
                title={t('Delete this file?')}
                description={t('This cannot be undone.')}
                okText={t('Delete')}
                cancelText={t('Cancel')}
                onConfirm={() => void remove(file)}
              >
                <Button danger aria-label={t('Delete: {file}', { file: label })}>{t('Delete')}</Button>
              </Popconfirm>
            </Flex>
          );
        })}
      </Flex>
    </LariModal>
  );
}
