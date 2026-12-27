import type { LariMessages } from '..';

/** Creating users, approving unseen requests and the conversations of automatic tests. */
export const ptBrAccounts: LariMessages = {
  'New user': 'Novo usuário',
  'Create user': 'Criar usuário',
  'To create the user, fill in: {fields}.': 'Para criar o usuário, preencha: {fields}.',
  'Set password link': 'Link para definir a senha',
  'Set password link for {name}': 'Link para {name} definir a senha',
  '{name} was created.': '{name} foi criado.',
  '{name} was created, but the link could not be made. Use "Reset password" on the row.': '{name} foi criado, mas o link não pôde ser gerado. Use "Redefinir senha" na linha.',
  'The person signs in with it and chooses a password from the link you get next.': 'A pessoa entra com ele e escolhe a senha pelo link que você recebe em seguida.',
  'It must be different from everyone else\'s.': 'Precisa ser diferente do de todas as outras pessoas.',
  'Could not create the user': 'Não foi possível criar o usuário',
  'Could not create the user.': 'Não foi possível criar o usuário.',
  'No users to show. Create one with “New user”, or people appear here when they first sign in.': 'Nenhum usuário para mostrar. Crie um com “Novo usuário”; as pessoas também aparecem aqui no primeiro acesso.',
  'Risk: changes data': 'Risco: altera dados',
  'Changes data': 'Altera dados',
  'Show automatic tests': 'Mostrar testes automáticos',
  'Hide automatic tests': 'Ocultar testes automáticos',
  'If you approve: {tool} runs now.': 'Se você aprovar: {tool} é executada agora.',
  'Approved {tool}. It will run in the background; the agent can read the result later.': '{tool} aprovada. Será executada em segundo plano; o agente pode ler o resultado depois.',
};
