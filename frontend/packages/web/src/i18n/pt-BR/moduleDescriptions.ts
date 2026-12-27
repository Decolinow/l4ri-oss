import type { LariMessages } from '..';

// The descriptions of the framework's modules (ModuleDescriptor), shown by the module and provider lists.
export const ptBrModuleDescriptions: LariMessages = {
  'Official provider API adapter for governed outbound email.': 'Adaptador da API oficial do provedor para envio controlado de e-mail.',
  'Extracts text from images in documents using the Tesseract OCR engine. Document extraction runs OCR on image attachments only for organizations that have enabled this module.': 'Extrai texto de imagens em documentos com o mecanismo de OCR Tesseract. A extração só roda OCR em anexos de imagem nas empresas que ligaram este módulo.',
  'RAG collection/document catalog metadata storage.': 'Armazenamento dos metadados do catálogo de coleções e documentos de RAG.',
  'Deterministic chat and hashed-word embeddings without a key or a network connection, for trials and smoke tests. Not a language model.': 'Chat determinístico e embeddings por hash de palavras, sem chave nem rede, para experimentar e testar. Não é um modelo de linguagem.',
  'Reusable prompt templates of the organization and nested prompt composition.': 'Modelos de instrução reutilizáveis da empresa, com composição de instruções aninhadas.',
  'Agent-associable skills of the organization with progressive tool disclosure.': 'Habilidades da empresa, ligadas a agentes, que liberam ferramentas aos poucos.',
  'Official LinkedIn UGC post adapter for governed content publishing.': 'Adaptador oficial de publicações do LinkedIn para publicação controlada de conteúdo.',
  'Official Graph API adapter for governed organic Facebook Page publishing.': 'Adaptador oficial da Graph API para publicação orgânica controlada em Páginas do Facebook.',
  'Official Graph API adapter for governed Instagram organic publishing (feed and Reels).': 'Adaptador oficial da Graph API para publicação orgânica controlada no Instagram (feed e Reels).',
  'Official Content Posting API adapter for governed video publishing.': 'Adaptador oficial da Content Posting API para publicação controlada de vídeos.',
  'Official X API v2 adapter for governed content publishing.': 'Adaptador oficial da API v2 do X para publicação controlada de conteúdo.',
  'Official YouTube Data API v3 adapter for governed video publishing.': 'Adaptador oficial da YouTube Data API v3 para publicação controlada de vídeos.',
  'No external service required — data lives in process memory and is lost on restart. Useful for local dev and proving the vector-store switching path of an organization.': 'Não precisa de serviço externo: os dados ficam na memória do processo e se perdem ao reiniciar. Útil para desenvolvimento local e para testar a troca de armazenamento vetorial.',
  'Exports the usage ledger, the generation rows and the daily rollups as Parquet files to the storage provider chosen for the usage-export storage usage, one folder per UTC day.': 'Exporta o livro de uso, as linhas de geração e as consolidações diárias como arquivos Parquet para o provedor de armazenamento escolhido para a exportação de uso, uma pasta por dia UTC.',
};
