import { Tooltip } from 'antd';
import { useAdminFormatters } from '../../hooks/useFormatters';
import { showsInReais, useUsdToBrlRate } from '../../utils/reais';

export interface LariMoneyProps {
  amount: number;
  /** ISO 4217 code; the tenant currency when omitted. */
  currency?: string | null;
  /** A leading mark for an estimate (for example `~`). */
  prefix?: string;
  className?: string;
}

/**
 * An amount of money written the one way the console writes a cost: the digits of the currency (`US$ 5.87`), `< US$ 0.01` under the
 * smallest unit, with the currency named by its symbol. The exact value (up to eight decimals) and the currency code are in the
 * tooltip, so a rounded figure never hides what was really spent. With an exchange rate a dollar amount reads in reais
 * (`R$ 29.35`, `< R$ 0.01`) and the tooltip keeps the dollars.
 */
export function LariMoney({ amount, currency, prefix, className }: LariMoneyProps) {
  const { formatCost, formatCostExact, currency: tenantCurrency } = useAdminFormatters();
  const code = (currency ?? tenantCurrency)?.trim().toUpperCase();
  const usdToBrl = useUsdToBrlRate();
  const text = showsInReais(code, usdToBrl) ? formatCost(amount * usdToBrl, 'BRL') : formatCost(amount, currency);
  const exact = formatCostExact(amount, currency);
  const detail = code && code !== 'TOKENS' ? `${exact} (${code})` : exact;
  return (
    <Tooltip title={detail}>
      <span className={className}>
        {prefix}{text}
      </span>
    </Tooltip>
  );
}
