import type { LariMessages } from '..';

export const ptBrTapi07: LariMessages = {
  'Encryption key': 'Chave de criptografia',
  'After the server gets a new encryption key, the values stored with the old one have to be written again.': 'Depois que o servidor recebe uma nova chave de criptografia, os valores guardados com a antiga precisam ser regravados.',
  'Failed to read the encryption key state.': 'Não foi possível ler a situação da chave de criptografia.',
  'Failed to start.': 'Não foi possível iniciar.',
  'Write {count} stored values again with the current key? Secrets keep their content; this is recorded in the activity log.': 'Regravar {count} valores guardados com a chave atual? O conteúdo dos segredos não muda; a ação fica no registro de atividade.',
  'Check how many stored values still depend on an old key. The check writes nothing.': 'Confira quantos valores guardados ainda dependem de uma chave antiga. A conferência não grava nada.',
  'Checking…': 'Conferindo…',
  'Writing again: {count} values done.': { one: 'Regravando: {count} valor pronto.', other: 'Regravando: {count} valores prontos.' },
  'No stored value depends on an old key. The old key can be removed from the server configuration.': 'Nenhum valor guardado depende de chave antiga. A chave antiga pode sair da configuração do servidor.',
  '{count} values depend on an old key.': { one: '{count} valor depende de uma chave antiga.', other: '{count} valores dependem de uma chave antiga.' },
  'The last check could not confirm that the old key can be removed.': 'A última conferência não confirmou que a chave antiga pode ser removida.',
  '{count} values could not be read with any configured key. Keep the old keys until they are replaced.': { one: '{count} valor não pôde ser lido com nenhuma chave configurada. Mantenha as chaves antigas até substituí-lo.', other: '{count} valores não puderam ser lidos com nenhuma chave configurada. Mantenha as chaves antigas até substituí-los.' },
  'Check': 'Conferir',
  'Write again': 'Regravar',
  'Write again with the current key': 'Regravar com a chave atual',
};
