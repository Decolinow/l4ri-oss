import React from 'react';
import { Flex, Typography } from 'antd';
import { LariTable } from '../../design-system/components/LariTable';
import { useFormatters } from '../../hooks/useFormatters';
import type { StorageCellValue, StorageTable as StorageTableData } from '../../types';
import { formatStorageValue } from './storageFormat';

type Row = Record<string, StorageCellValue>;

/** One table of a storage card: the columns and rows the source sent, each value in its unit, and a note when the source stopped at a cap. */
export function StorageTableView({ table }: { table: StorageTableData }) {
  const { formatNumber } = useFormatters();

  return (
    <Flex vertical gap={4} data-testid={`storage-table-${table.key}`}>
      <Typography.Text strong>{table.title}</Typography.Text>
      {table.rows.length === 0 ? (
        <Typography.Text type="secondary">No rows.</Typography.Text>
      ) : (
        <LariTable<Row>
          size="small"
          pagination={false}
          rowKey={(_row: Row, index?: number) => String(index)}
          dataSource={table.rows}
          columns={table.columns.map((column) => ({
            title: column.label,
            key: column.key,
            render: (_value: unknown, row: Row) => formatStorageValue(row[column.key], column.unit, formatNumber),
          }))}
        />
      )}
      {table.truncated && (
        <Typography.Text type="secondary">Truncated: the source stopped at its cap, so these figures are lower bounds.</Typography.Text>
      )}
    </Flex>
  );
}
