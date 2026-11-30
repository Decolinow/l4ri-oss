import React, { useState } from 'react';
import { RagSource } from '../../types';
import { LariExpandableCard } from '../../design-system/components/LariExpandableCard';
import { Progress } from 'antd';
import { BookOutlined as BookOpen } from '@ant-design/icons';

export const RagSourcesView = ({ sources }: { sources: RagSource[] }) => {
  const [isOpen, setIsOpen] = useState(false);
  if (!sources?.length) return null;
  return <div className="sources"><LariExpandableCard className="sources__card" title={`${sources.length} sources consulted`} icon={<BookOpen className="lari-u-font-size-14px" />} open={isOpen} onOpenChange={setIsOpen}>
    <div className="sources__list">
      {sources.map((source, index) => (
        <article key={`${source.documentId}-${index}`} className="source-card">
          <div className="source-card__header">
            <span>{source.fileName}</span>
            <span className="source-card__score">
              <Progress type="circle" percent={Math.round(source.score * 100)} size={28} />
            </span>
          </div>
          <p>{source.contentSnippet}</p>
        </article>
      ))}
    </div>
  </LariExpandableCard></div>;
};




