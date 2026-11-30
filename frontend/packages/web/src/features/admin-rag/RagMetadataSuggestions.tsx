import React from 'react';
import { RagMetadataSuggestions as RagMetadataSuggestionsType } from '../../types';
import {
  RagDescriptionMeta,
  RagDescriptionStatus,
} from '../../hooks/useRagDocumentPreview';
import { Button, Card, Space, Tag, Typography } from 'antd';
import { LoadingOutlined as Loader2 } from '@ant-design/icons';
import { LariAlert } from '../../design-system/components/LariAlert';

/**
 * Reviewable metadata suggestions. Nothing is applied automatically: every
 * suggestion remains behind an explicit action so indexing stays predictable.
 */
export function RagMetadataSuggestions({
  suggestions,
  onApplyTitle,
  onApplyKeywords,
  descriptionStatus,
  descriptionError,
  descriptionMeta,
  onGenerateDescription,
  onApplyDescription,
  onDiscardDescription,
}: {
  suggestions: RagMetadataSuggestionsType;
  onApplyTitle: (title: string) => void;
  onApplyKeywords: (keywords: string[]) => void;
  descriptionStatus: RagDescriptionStatus;
  descriptionError: string | null;
  descriptionMeta: RagDescriptionMeta | null;
  onGenerateDescription: () => void;
  onApplyDescription: (description: string) => void;
  onDiscardDescription: () => void;
}) {
  return (
    <Card className="rag-metadata-suggestions" title="Suggested metadata" size="small">
      <Space orientation="vertical" size="middle" className="lari-u-width-100-percent">
        <Card size="small" type="inner" className="rag-metadata-suggestions__row">
          <Space align="start" className="lari-u-width-100-percent lari-u-justify-content-space-between">
            <div>
              <Typography.Text type="secondary">Title</Typography.Text>
              <div className="rag-suggestions__text"><Typography.Text strong>{suggestions.suggestedTitle || 'No suggestion'}</Typography.Text></div>
            </div>
            <Button
              type="default"
              aria-label="Apply suggested title"
              disabled={!suggestions.suggestedTitle}
              onClick={() => onApplyTitle(suggestions.suggestedTitle)}
            >
              Apply title
            </Button>
          </Space>
        </Card>

        <Card size="small" type="inner" className="rag-metadata-suggestions__row">
          <Space align="start" className="lari-u-width-100-percent lari-u-justify-content-space-between">
            <div>
              <Typography.Text type="secondary">Keywords</Typography.Text>
              <div aria-label="Suggested keywords" className="rag-suggestions__text">
                {suggestions.suggestedKeywords.length === 0
                  ? <Typography.Text type="secondary">No keyword suggestions.</Typography.Text>
                  : suggestions.suggestedKeywords.map((keyword) => <Tag key={keyword}>{keyword}</Tag>)}
              </div>
            </div>
            <Button
              type="default"
              aria-label="Apply suggested keywords"
              disabled={suggestions.suggestedKeywords.length === 0}
              onClick={() => onApplyKeywords(suggestions.suggestedKeywords)}
            >
              Apply keywords
            </Button>
          </Space>
        </Card>

        {suggestions.llmAvailable && (
          <Card size="small" type="inner" className="rag-metadata-suggestions__description">
            <Space orientation="vertical" className="lari-u-width-100-percent">
              <Space className="lari-u-width-100-percent lari-u-justify-content-space-between">
                <Typography.Text type="secondary">Description (LLM judge)</Typography.Text>
                <Button
                  type="default"
                  aria-label="Generate description with LLM"
                  aria-busy={descriptionStatus === 'generating'}
                  disabled={descriptionStatus === 'generating'}
                  onClick={onGenerateDescription}
                  icon={descriptionStatus === 'generating' ? <Loader2  className="spin lari-u-font-size-14px" /> : undefined}
                >
                  Generate description with LLM
                </Button>
              </Space>

              {descriptionStatus === 'error' && (
                <Typography.Text type="danger" role="alert">
                  {descriptionError || 'Failed to generate a description.'}
                </Typography.Text>
              )}

              {descriptionStatus === 'ready' && suggestions.suggestedDescription && (
                <Card size="small">
                  <Space orientation="vertical" className="lari-u-width-100-percent">
                    <Typography.Paragraph className="lari-u-margin-bottom-0 rag-suggestions__text">
                      {suggestions.suggestedDescription}
                    </Typography.Paragraph>
                    {descriptionMeta && (
                      <Typography.Text type="secondary" className="rag-suggestions__text">
                        Confidence {Math.round(descriptionMeta.confidence * 100)}%
                        {descriptionMeta.evidence.length > 0
                          ? ` · Evidence: ${descriptionMeta.evidence.join(' · ')}`
                          : ''}
                      </Typography.Text>
                    )}
                    <Space>
                      <Button aria-label="Discard suggested description" onClick={onDiscardDescription}>
                        Discard
                      </Button>
                      <Button
                        type="primary"
                        aria-label="Apply suggested description"
                        onClick={() => onApplyDescription(suggestions.suggestedDescription!)}
                      >
                        Apply description
                      </Button>
                    </Space>
                  </Space>
                </Card>
              )}
            </Space>
          </Card>
        )}

        <LariAlert tone="note" className="rag-metadata-suggestions__disclaimer">
          Suggestions are drafts. Review before indexing.
        </LariAlert>
      </Space>
    </Card>
  );
}






