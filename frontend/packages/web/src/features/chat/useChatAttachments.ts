import React, { useEffect, useRef, useState } from 'react';
import { useCountdown } from '../../hooks/useCountdown';
import { parseRetryAfter } from '../../services/http/retryAfter';
import type { ChatImageAttachment, FileContent } from '../../types';
import { isUploadableImage, MAX_IMAGES_PER_MESSAGE, uploadChatImage } from './imageUpload';
import { IMAGE_UPLOAD_OFF, type ImageUploadLimits } from './longInput';
import { refusalReason, uploadFailureMessage } from './uploadRefusal';
import { t, tn } from '../../i18n';

const MAX_ATTACHMENTS = 10;
const MAX_ATTACHMENT_BYTES = 25 * 1024 * 1024;

/** What the composer holds besides the text: the parsed files, the pictures, and the state of their upload. */
export function useChatAttachments(apiFetch: (path: string, init?: RequestInit) => Promise<Response>, isChatBusy: boolean) {
  const [attachments, setAttachments] = useState<FileContent[]>([]);
  const [images, setImages] = useState<ChatImageAttachment[]>([]);
  const [imageUpload, setImageUpload] = useState<ImageUploadLimits>(IMAGE_UPLOAD_OFF);
  const imagePreviewUrls = useRef(new Set<string>());
  const [isUploading, setIsUploading] = useState(false);
  const [uploadThrottledUntil, setUploadThrottledUntil] = useState<Date | null>(null);
  const [uploadError, setUploadError] = useState<string | null>(null);
  const uploadThrottledSecondsRemaining = useCountdown(uploadThrottledUntil);
  const isUploadThrottled = uploadThrottledSecondsRemaining !== null;
  const fileInputRef = useRef<HTMLInputElement>(null);

  const handleFileUpload = async (event: React.ChangeEvent<HTMLInputElement>) => {
    const files = event.target.files;
    if (!files?.length) return;
    await uploadFiles(Array.from(files));
  };

  // Each refusal is added to what the others said, so one refused file does not hide why another was left out.
  const addUploadError = (message: string) => setUploadError((current) => (current ? `${current} ${message}` : message));

  // The one way a file reaches a message: the attach button, a drop on the composer and a paste of a copied file all come here.
  const uploadFiles = async (selectedFiles: File[]) => {
    if (!selectedFiles.length || isUploading || isChatBusy || isUploadThrottled) return;
    setUploadThrottledUntil(null);
    setUploadError(null);
    const failedFiles: string[] = [];
    const pictures = selectedFiles.filter((file) => isUploadableImage(file, imageUpload));
    if (pictures.length) {
      selectedFiles = selectedFiles.filter((file) => !pictures.includes(file));
      const throttled = !(await attachPictures(pictures));
      if (throttled || !selectedFiles.length) {
        if (fileInputRef.current) fileInputRef.current.value = '';
        return;
      }
    }

    const availableSlots = Math.max(0, MAX_ATTACHMENTS - attachments.length);
    if (selectedFiles.length > availableSlots) {
      addUploadError(t('You can attach up to {max} files per message.', { max: MAX_ATTACHMENTS }));
      if (fileInputRef.current) fileInputRef.current.value = '';
      return;
    }

    const invalidFiles = selectedFiles.filter((file) => file.size <= 0 || file.size > MAX_ATTACHMENT_BYTES);
    if (invalidFiles.length > 0) {
      const empty = invalidFiles.filter((file) => file.size <= 0);
      const large = invalidFiles.filter((file) => file.size > MAX_ATTACHMENT_BYTES);
      if (empty.length === 1) addUploadError(t('{name} is empty.', { name: empty[0].name }));
      else if (empty.length > 1) addUploadError(tn(empty.length, '{count} file is empty.', '{count} files are empty.'));
      if (large.length === 1) addUploadError(t('{name} is larger than 25 MB.', { name: large[0].name }));
      else if (large.length > 1) addUploadError(tn(large.length, '{count} file is larger than 25 MB.', '{count} files are larger than 25 MB.'));
      selectedFiles = selectedFiles.filter((file) => !invalidFiles.includes(file));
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
          if (data.warning) addUploadError(`${data.fileName}: ${data.warning}`);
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
          // A refusal says why, and sending the same file again cannot change it.
          const reason = await refusalReason(response);
          if (reason === null) failedFiles.push(file.name);
          else addUploadError(uploadFailureMessage(file.name, reason));
        }
      }
    } catch (uploadError) {
      console.error('Upload failed', uploadError);
      failedFiles.push(selectedFiles[0]?.name || t('selected file'));
    } finally {
      setIsUploading(false);
      if (failedFiles.length > 0) {
        addUploadError(
          failedFiles.length === 1
            ? uploadFailureMessage(failedFiles[0], null)
            : tn(failedFiles.length, 'Could not attach {count} file. Select them again to retry.', 'Could not attach {count} files. Select them again to retry.')
        );
      }
      if (fileInputRef.current) fileInputRef.current.value = '';
    }
  };

  // Pictures go to the media route one by one and stay in the composer as thumbnails. A refused one is reported and the rest of
  // the selection still goes on; false means the host is throttling uploads, so nothing else should be sent now.
  const attachPictures = async (pictures: File[]): Promise<boolean> => {
    if (images.length + pictures.length > MAX_IMAGES_PER_MESSAGE) {
      addUploadError(tn(MAX_IMAGES_PER_MESSAGE, 'You can attach {count} picture per message.', 'You can attach {count} pictures per message.'));
      return true;
    }
    setIsUploading(true);
    try {
      for (const file of pictures) {
        const result = await uploadChatImage(file, imageUpload, apiFetch);
        if (!result.ok) {
          if (result.throttledUntil !== undefined) {
            setUploadThrottledUntil(result.throttledUntil);
            return false;
          }
          addUploadError(result.error);
          continue;
        }
        imagePreviewUrls.current.add(result.image.previewUrl ?? '');
        setImages((current) => [...current, result.image]);
      }
      return true;
    } catch (uploadFailure) {
      console.error('Picture upload failed', uploadFailure);
      addUploadError(t('Could not attach {name}. Select it again to retry.', { name: pictures[0]?.name || t('the picture') }));
      return true;
    } finally {
      setIsUploading(false);
    }
  };

  const removeImage = (image: ChatImageAttachment) => {
    setImages((current) => current.filter((item) => item.mediaId !== image.mediaId));
    // A removed picture is not kept in the person's media quota for a week: best effort, the retention removes it anyway.
    void apiFetch(`/api/lari/media/${encodeURIComponent(image.mediaId)}`, { method: 'DELETE' }).catch(() => undefined);
    if (image.previewUrl) {
      URL.revokeObjectURL(image.previewUrl);
      imagePreviewUrls.current.delete(image.previewUrl);
    }
  };

  // The thumbnails of sent messages stay on screen, so the object URLs are released only when the chat goes away.
  useEffect(() => {
    const urls = imagePreviewUrls.current;
    return () => {
      urls.forEach((url) => url && URL.revokeObjectURL(url));
      urls.clear();
    };
  }, []);

  return {
    attachments, setAttachments, images, setImages, imageUpload, setImageUpload, isUploading, uploadError, setUploadError,
    setUploadThrottledUntil, uploadThrottledSecondsRemaining, isUploadThrottled, fileInputRef, handleFileUpload, uploadFiles, removeImage,
  };
}
