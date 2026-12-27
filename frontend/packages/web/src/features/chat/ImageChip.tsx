import React from 'react';
import { X } from 'lucide-react';
import { ChatImageAttachment } from '../../types';
import { t } from '../../i18n';

/** A picture attached to a message: its thumbnail and name, with a remove button while it is still in the composer. */
export const ImageChip = ({
  image,
  onRemove,
}: {
  image: ChatImageAttachment;
  onRemove?: () => void;
}) => (
  <div className="image-chip">
    {image.previewUrl
      ? <img className="image-chip__thumb" src={image.previewUrl} alt="" />
      : <span className="image-chip__thumb image-chip__thumb--empty" aria-hidden="true" />}
    <span className="image-chip__name">{image.fileName}</span>
    {onRemove && (
      <button
        type="button"
        onClick={onRemove}
        className="icon-button icon-button--tiny"
        aria-label={t('Remove {name}', { name: image.fileName })}
      >
        <X size={13} />
      </button>
    )}
  </div>
);
