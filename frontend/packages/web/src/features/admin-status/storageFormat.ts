import type { StorageCellValue, StorageUnit } from '../../types';

const BYTE_UNITS = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB'];

/** "1.5 MiB": binary units, one decimal from KiB up, whole bytes below. */
export function formatBytes(bytes: number, formatNumber: (value: number) => string = (value) => String(value)): string {
  if (!Number.isFinite(bytes) || bytes < 0) return '-';
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < BYTE_UNITS.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return unit === 0 ? `${formatNumber(Math.round(value))} B` : `${formatNumber(Math.round(value * 10) / 10)} ${BYTE_UNITS[unit]}`;
}

/** A value of a card or a table cell in its unit; null is "-". */
export function formatStorageValue(
  value: StorageCellValue | undefined,
  unit: StorageUnit | null,
  formatNumber: (value: number) => string,
): string {
  if (value === null || value === undefined) return '-';
  if (typeof value === 'number') {
    if (unit === 'bytes') return formatBytes(value, formatNumber);
    if (unit === 'percent') return `${formatNumber(value)}%`;
    return formatNumber(value);
  }
  return String(value);
}
