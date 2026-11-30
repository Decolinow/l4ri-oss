import React from 'react';
import { Button, Tooltip } from 'antd';
import { LariStatusTag } from '../../design-system/components/LariStatusTag';
import { WarningOutlined as AlertTriangle } from '@ant-design/icons';

const GRAPH_INCOMPLETE = 'graph_incomplete';

/** What the admin confirms before a graph rebuild: the vectors stay as they are, but the extraction is billed. */
export const GRAPH_REBUILD_CONFIRMATION =
  'Rebuild the knowledge graph of this document? The text is already indexed, so no embedding cost occurs. '
  + 'Entity extraction tokens will be charged to your usage. The document stays searchable while it runs.';

/** Operator-facing explanation of a non-fatal document warning code. */
export function describeRagDocumentWarning(warning: string): string {
  return warning === GRAPH_INCOMPLETE
    ? 'Indexed, but the knowledge graph is incomplete for this document; rebuild the graph to retry (no embedding cost).'
    : `Indexed, with a warning: ${warning}.`;
}

/**
 * Compact tag for the non-fatal `warning` of a Ready document (for example `graph_incomplete`: searchable, but entity
 * extraction or the graph write failed). Renders nothing when the document has no warning. For `graph_incomplete` it also
 * offers the "Rebuild graph" action when `onRebuildGraph` is given; while a rebuild runs the action is disabled and says so.
 */
export function RagDocumentWarning({
  warning,
  documentTitle,
  onRebuildGraph,
  rebuilding = false,
}: {
  warning?: string | null;
  documentTitle?: string;
  onRebuildGraph?: () => void;
  rebuilding?: boolean;
}) {
  if (!warning) return null;
  const text = describeRagDocumentWarning(warning);
  const canRebuild = warning === GRAPH_INCOMPLETE && onRebuildGraph !== undefined;
  return (
    <>
      <Tooltip title={text}>
        <LariStatusTag
          status={warning === GRAPH_INCOMPLETE ? 'Graph incomplete' : 'Warning'}
          tone="warning"
          icon={<AlertTriangle />}
          className="rag-document-warning"
          data-testid="rag-document-warning"
          tabIndex={0}
          aria-label={text}
        />
      </Tooltip>
      {canRebuild && (
        <Button
          size="small"
          loading={rebuilding}
          disabled={rebuilding}
          data-testid="rag-rebuild-graph"
          aria-label={`Rebuild graph of ${documentTitle ?? 'the document'}`}
          onClick={(event) => {
            event.stopPropagation();
            onRebuildGraph?.();
          }}
        >
          {rebuilding ? 'Rebuilding graph' : 'Rebuild graph'}
        </Button>
      )}
    </>
  );
}
