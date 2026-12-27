import React from 'react';
import { FileText, X } from 'lucide-react';
import { FileContent } from '../../types';
import { t } from '../../i18n';

export const FilePreview = ({
  file,
  onRemove,
}: {
  file: FileContent;
  onRemove?: () => void;
}) => (
  <div className="file-chip">
    <span className="file-chip__icon">
      <FileText size={15} strokeWidth={1.8} />
    </span>
    <span className="file-chip__name">{file.fileName}</span>
    {onRemove && (
      <button
        type="button"
        onClick={onRemove}
        className="icon-button icon-button--tiny"
        aria-label={t('Remove {name}', { name: file.fileName })}
      >
        <X size={13} />
      </button>
    )}
  </div>
);
