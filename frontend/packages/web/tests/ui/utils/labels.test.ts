import { describe, expect, it } from 'vitest';
import { humanize, statusTone } from '../../../dist/utils/labels.js';

describe('humanize', () => {
  const cases: Array<[string, string]> = [
    ['NotDiscovered', 'Not discovered'],
    ['EnvironmentVariable', 'Environment variable'],
    ['RecencyImportance', 'Recency importance'],
    ['ScoreMerge', 'Score merge'],
    ['ToolResult', 'Tool result'],
    ['pending_approval', 'Pending approval'],
    ['disabled-by-error', 'Disabled by error'],
    ['NOT_DISCOVERED', 'Not discovered'],
    ['tenant', 'Tenant'],
    ['Ready', 'Ready'],
    ['camelCaseValue', 'Camel case value'],
    ['NãoDescoberto', 'Não descoberto'],
    ['estado_ação', 'Estado ação'],
  ];
  it.each(cases)('%s -> %s', (input, expected) => {
    expect(humanize(input)).toBe(expected);
  });

  const acronyms: Array<[string, string]> = [
    ['RAG', 'RAG'],
    ['RagCollection', 'RAG collection'],
    ['RAGCollection', 'RAG collection'],
    ['McpServer', 'MCP server'],
    ['mcp_server', 'MCP server'],
    ['ApiKey', 'API key'],
    ['api_key', 'API key'],
    ['BaseUrl', 'Base URL'],
    ['user_id', 'User ID'],
    ['LlmProvider', 'LLM provider'],
    ['SsoLogin', 'SSO login'],
    ['UTC', 'UTC'],
  ];
  it.each(acronyms)('keeps acronyms upper case: %s -> %s', (input, expected) => {
    expect(humanize(input)).toBe(expected);
  });

  const untouched = [
    '',
    '   ',
    'Pending review',
    'a1b2c3d4-e5f6-7890-abcd-ef1234567890',
    'A1B2C3D4-E5F6-7890-ABCD-EF1234567890',
    '12345',
    '3d-model',
    'report.pdf',
    'https://example.test/path',
    'user@example.test',
    'already, readable text',
  ];
  it.each(untouched)('passes %j through untouched', (input) => {
    expect(humanize(input)).toBe(input);
  });

  it('does not throw for non-string input', () => {
    expect(humanize(undefined as unknown as string)).toBe('');
    expect(humanize(null as unknown as string)).toBe('');
  });

  it('does not depend on the runtime locale (no dotless i)', () => {
    expect(humanize('InfoTitle')).toBe('Info title');
    expect(humanize('IMPORTANT_ITEM')).toBe('Important item');
  });
});

describe('statusTone', () => {
  const table: Array<[string, ReturnType<typeof statusTone>]> = [
    ['enabled', 'success'], ['Active', 'success'], ['ok', 'success'], ['OK', 'success'],
    ['completed', 'success'], ['Success', 'success'], ['healthy', 'success'], ['Ready', 'success'],
    ['approved', 'success'], ['connected', 'success'],
    ['running', 'info'], ['Started', 'info'], ['processing', 'info'], ['Pending', 'info'],
    ['queued', 'info'], ['executing', 'info'], ['streaming', 'info'],
    ['warning', 'warning'], ['Degraded', 'warning'], ['paused', 'warning'],
    ['NeedsReview', 'warning'], ['needs_attention', 'warning'], ['pending_approval', 'warning'],
    ['AwaitingApproval', 'warning'],
    ['failed', 'error'], ['Error', 'error'], ['disabled-by-error', 'error'], ['DisabledByError', 'error'],
    ['blocked', 'error'], ['Rejected', 'error'],
    ['disabled', 'neutral'], ['inactive', 'neutral'], ['cancelled', 'neutral'], ['NotDiscovered', 'neutral'],
    ['Tenant', 'neutral'], ['something else', 'neutral'], ['', 'neutral'],
  ];
  it.each(table)('%s -> %s', (input, expected) => {
    expect(statusTone(input)).toBe(expected);
  });

  it('normalises case and separators to the same key', () => {
    expect(statusTone('DISABLED_BY_ERROR')).toBe('error');
    expect(statusTone(' not-discovered ')).toBe('neutral');
    expect(statusTone('In Progress')).toBe('info');
  });

  it('is neutral for non-string input', () => {
    expect(statusTone(undefined as unknown as string)).toBe('neutral');
  });
});
