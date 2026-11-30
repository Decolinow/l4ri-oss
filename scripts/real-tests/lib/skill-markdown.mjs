// A small SKILL.md writer and reader for the skills scenarios (no network). It mirrors the frontmatter subset of the host codec
// (docs/skills/index.md): name, display-name, description, allowed-tools (a block list), tags (a flow list) and version, then the
// Markdown body. Unit-tested in scripts/tests/real-tests-hooks-skills.test.mjs.

const needsQuotes = (value) => value.length === 0 || /[\n\r]|: /.test(value) || /^[-[#"']/.test(value) || value !== value.trim();
const scalar = (value) => (needsQuotes(value) ? `"${value.replace(/\\/g, '\\\\').replace(/"/g, '\\"').replace(/\r/g, '\\r').replace(/\n/g, '\\n')}"` : value);

/** Builds a SKILL.md. `extraFrontmatter` lines (for example an unknown key) are written verbatim before the closing delimiter. */
export function buildSkillMarkdown({ name, displayName, description, allowedTools = [], tags = [], version, body, extraFrontmatter = [] }) {
  const lines = ['---', `name: ${scalar(name)}`];
  if (displayName) lines.push(`display-name: ${scalar(displayName)}`);
  lines.push(`description: ${scalar(description)}`);
  if (allowedTools.length > 0) lines.push('allowed-tools:', ...allowedTools.map((tool) => `  - ${scalar(tool)}`));
  if (tags.length > 0) lines.push(`tags: [${tags.join(', ')}]`);
  if (version !== undefined) lines.push(`version: ${version}`);
  lines.push(...extraFrontmatter, '---', '');
  return `${lines.join('\n')}\n${body}`;
}

const unscalar = (raw) => {
  const text = raw.trim();
  if (text.length >= 2 && text.startsWith('"') && text.endsWith('"')) return text.slice(1, -1).replace(/\\(.)/g, (_, c) => ({ n: '\n', r: '\r' })[c] ?? c);
  if (text.length >= 2 && text.startsWith("'") && text.endsWith("'")) return text.slice(1, -1);
  return text;
};

/** Reads a SKILL.md the way the host writes it: { name, displayName, description, allowedTools, tags, version, body }, or throws. */
export function parseSkillMarkdown(markdown) {
  const lines = String(markdown).replace(/\r\n/g, '\n').split('\n');
  if (lines[0]?.trim() !== '---') throw new Error('the file does not start with ---');
  const end = lines.indexOf('---', 1);
  if (end < 0) throw new Error('the frontmatter is not closed');
  const out = { allowedTools: [], tags: [] };
  for (let i = 1; i < end; i++) {
    const colon = lines[i].indexOf(':');
    if (colon < 0) continue;
    const key = lines[i].slice(0, colon).trim().toLowerCase();
    const rest = lines[i].slice(colon + 1).trim();
    if (key === 'allowed-tools' && rest === '') {
      while (i + 1 < end && /^\s+-/.test(lines[i + 1])) out.allowedTools.push(unscalar(lines[++i].replace(/^\s*-/, '')));
    } else if (key === 'tags') out.tags = rest.replace(/^\[|\]$/g, '').split(',').map((tag) => unscalar(tag)).filter(Boolean);
    else if (key === 'name') out.name = unscalar(rest);
    else if (key === 'display-name') out.displayName = unscalar(rest);
    else if (key === 'description') out.description = unscalar(rest);
    else if (key === 'version') out.version = Number(rest);
  }
  const body = lines.slice(end + 1);
  if (body.length > 0 && body[0] === '') body.shift();
  out.body = body.join('\n');
  return out;
}
