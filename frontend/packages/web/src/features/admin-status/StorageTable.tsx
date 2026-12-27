import React from 'react';
import { Flex, Typography } from 'antd';
import { LariDataTable } from '../../design-system/components/LariDataTable';
import { useAdminFormatters } from '../../hooks/useFormatters';
import type { StorageCellValue, StorageTable as StorageTableData } from '../../types';
import { formatStorageValue } from './storageFormat';
import { t } from '../../i18n';

type Row = Record<string, StorageCellValue>;

/** One table of a storage card: the columns and rows the source sent, each value in its unit, and a note when the source stopped at a cap. */
export function StorageTableView({ table }: { table: StorageTableData }) {
  const { formatNumber } = useAdminFormatters();

  return (
    <Flex vertical gap={4} data-testid={`storage-table-${table.key}`}>
      <Typography.Text strong>{table.title}</Typography.Text>
      {table.rows.length === 0 ? (
        <Typography.Text type="secondary">{t('No rows.')}</Typography.Text>
      ) : (
        <LariDataTable<Row>
          layout="table"
          aria-label={table.title}
          items={table.rows}
          getKey={(row) => String(table.rows.indexOf(row))}
          itemNoun={t('rows')}
          columns={table.columns.map((column) => ({
            header: column.label,
            key: column.key,
            render: (row: Row) => formatStorageValue(row[column.key], column.unit, formatNumber),
          }))}
        />
      )}
      {table.truncated && (
        <Typography.Text type="secondary">{t('Truncated: the source stopped at its cap, so these figures are lower bounds.')}</Typography.Text>
      )}
    </Flex>
  );
}
