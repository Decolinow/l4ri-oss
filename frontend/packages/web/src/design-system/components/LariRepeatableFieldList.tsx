import { ReactNode } from 'react';
import { Button, Flex, Space } from 'antd';
import { DeleteOutlined, PlusOutlined } from '@ant-design/icons';
import { t } from '../../i18n';

export interface LariRepeatableFieldListProps<T> {
  items: T[];
  onChange: (items: T[]) => void;
  /** Renders one row's fields; call `update` with a partial patch on change. */
  renderItem: (item: T, index: number, update: (patch: Partial<T>) => void) => ReactNode;
  createItem: () => T;
  addLabel?: string;
  removeLabel?: string;
  className?: string;
}

/**
 * New component, no current equivalent - targets ApiToolsPanel's
 * parameter/header editors and other forms with a variable number of entries.
 *
 * Deliberately NOT built on antd's Form.List: every intended consumer
 * manages its array in plain useState (e.g. ApiToolsPanel's
 * `apiDraft.headers`), not through an antd <Form> instance, and Form.List
 * requires one. This is a controlled-array component instead, matching
 * that existing pattern while getting antd's Button/Space styling.
 */
export function LariRepeatableFieldList<T>({
  items,
  onChange,
  renderItem,
  createItem,
  addLabel = t('Add'),
  removeLabel = t('Remove'),
  className,
}: LariRepeatableFieldListProps<T>) {
  return (
    <Flex className={className} vertical gap="small">
      {items.map((item, index) => (
        // eslint-disable-next-line react/no-array-index-key
        <Space key={index} align="start">
          {renderItem(item, index, (patch) => onChange(
            items.map((current, currentIndex) => (currentIndex === index ? { ...current, ...patch } : current)),
          ))}
          <Button
            type="text"
            danger
            aria-label={removeLabel}
            icon={<DeleteOutlined aria-hidden="true" />}
            onClick={() => onChange(items.filter((_, currentIndex) => currentIndex !== index))}
          />
        </Space>
      ))}
      <Button type="dashed" icon={<PlusOutlined aria-hidden="true" />} onClick={() => onChange([...items, createItem()])}>
        {addLabel}
      </Button>
    </Flex>
  );
}
