/**
 * The stored report writes its cost in US dollars; with a price of the dollar it reads in reais, like the rest of the page. The
 * stored figure is rounded to cents of a dollar, so the plan's own spend, when given, is converted instead: both figures on the
 * page then agree.
 */
export function reportInReais(report: string, usdToBrl: number | null, spentUsd?: number | null): string {
  if (usdToBrl === null) return report;
  return report.replace(/^(Cost|Custo): (\d[\d.]*(?:,\d+)?) USD\./m, (_line, label: string, amount: string) => {
    const usd = spentUsd ?? Number(label === 'Custo' ? amount.replace(/\./g, '').replace(',', '.') : amount);
    const reais = new Intl.NumberFormat('pt-BR', { style: 'currency', currency: 'BRL' }).format(usd * usdToBrl);
    return `${label}: ${reais}.`;
  });
}
