export interface EmbeddingPricingOverride {
  id: string;
  provider: string;
  modelName: string;
  pricePer1M: number;
  currency: string;
  updatedAt: string;
  updatedBy: string;
}
