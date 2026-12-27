#!/usr/bin/env node
// Changelog fragments: their format, and the check that a change that needs one brings one. Local git only, no network.
// Usage: node scripts/check-changelog.mjs [--from <ref>] [--to <ref>] [--repo <dir>]
//   * every file under changelog/unreleased/ is a well-formed fragment (the working tree, or --to when given);
//   * every feat, fix, perf or breaking commit of the range adds or changes a fragment, or says "Changelog: skip";
//     a breaking one needs a fragment of type breaking.
// The range is --from..--to. Without a usable --from it is what --to (default HEAD) adds to origin/develop, origin/main
// and, from another branch, the local develop. Commits made before changelog/README.md was added are never checked.
// changelog/checked-from may name one commit: the history up to it was reviewed, its entries written as fragments after
// the fact, and it is not checked again. A clone that does not have that commit ignores the file.
// Exit codes: 0 ok, 1 problems, 2 usage or git error.
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, join, posix, resolve } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

export const fragmentsDir = 'changelog/unreleased';
export const fragmentTypes = { breaking: 'Breaking changes', security: 'Security', added: 'Added', changed: 'Changed', fixed: 'Fixed', documentation: 'Documentation' };

const fragmentName = /^[a-z0-9][a-z0-9._-]*\.md$/;
const scopePattern = /^[a-z0-9][a-z0-9-]*(,[a-z0-9][a-z0-9-]*)*$/;
/** A link inside a fragment is relative to the fragment; CHANGELOG.md sits at the root, two levels up. */
const toRoot = '../../';

export const rootLinks = (text) => text.replaceAll(`](${toRoot}`, '](');

export function git(repo, args) {
  return execFileSync('git', ['-C', repo, '-c', 'core.quotepath=off', ...args], { encoding: 'utf8', maxBuffer: 256 * 1024 * 1024, stdio: ['ignore', 'pipe', 'pipe'] });
}

export function resolveCommit(repo, ref) {
  try { return git(repo, ['rev-parse', '--verify', '--quiet', `${ref}^{commit}`]).trim() || null; } catch { return null; }
}

/** Parses one fragment. `exists(path)` says whether a repository path (root relative) exists. */
export function parseFragment(name, content, exists) {
  const errors = [];
  if (!fragmentName.test(name)) errors.push('the file name must be lower-case words joined by dashes, ending in .md, directly in the folder');
  const match = /^---\n([\s\S]*?)\n?---\n([\s\S]*)$/.exec(content.replace(/^﻿/, '').replace(/\r\n/g, '\n'));
  if (!match) return { errors: [...errors, 'no header: the file starts with a "---" line, then "type: ...", then a "---" line'], fragment: null };
  const header = {};
  for (const line of match[1].split('\n').filter((l) => l.trim())) {
    const pair = /^([a-z]+):\s*(.*?)\s*$/.exec(line);
    if (!pair) errors.push(`header line is not "key: value": ${line}`);
    else if (!['type', 'scope'].includes(pair[1])) errors.push(`unknown header key "${pair[1]}" (only type and scope)`);
    else if (pair[1] in header) errors.push(`"${pair[1]}" appears twice`);
    else header[pair[1]] = pair[2];
  }
  if (!header.type) errors.push('type is missing');
  else if (!Object.hasOwn(fragmentTypes, header.type)) errors.push(`unknown type "${header.type}" (${Object.keys(fragmentTypes).join(', ')})`);
  if ('scope' in header && !scopePattern.test(header.scope)) errors.push(`scope "${header.scope}" must be lower-case words, for example web or runtime,web`);

  const body = match[2].trim();
  const lines = body.split('\n').map((l) => l.trim());
  if (!body) errors.push('no text after the header');
  if (lines.some((l) => !l)) errors.push('the text must be one paragraph (one entry per file)');
  if (lines.some((l) => /^(#{1,6} |[-*+] |\d+\. |>|\||```|~~~)/.test(l))) errors.push('the text must be plain text: no list, heading, quote, table or code block');
  if (body.includes('<!--')) errors.push('the text must not contain an HTML comment');
  const text = lines.join(' ').replace(/\s+/g, ' ').replace(/[.\s]+$/, '');

  for (const [, target] of text.replace(/`[^`]*`/g, '').matchAll(/\]\(([^)\s]+)/g)) {
    if (/^(https?|mailto):/i.test(target)) continue;
    if (!target.startsWith(toRoot)) { errors.push(`link ${target}: write links to the repository from the fragment folder, starting with ${toRoot} (for example ${toRoot}docs/upgrading.md)`); continue; }
    const path = posix.normalize(target.slice(toRoot.length).split('#')[0]);
    if (path.startsWith('..') || !exists(path)) errors.push(`link ${target}: the file does not exist`);
  }
  return { errors, fragment: errors.length > 0 ? null : { name, type: header.type, scope: header.scope ?? '', text } };
}

/** Reads every fragment of a commit, or of the working tree when `ref` is null. Ordered by file name. */
export function readFragments(repo, ref = null) {
  let names = [];
  if (ref) {
    names = git(repo, ['ls-tree', '-r', '--name-only', ref, '--', `${fragmentsDir}/`]).split('\n').filter(Boolean).map((p) => p.slice(fragmentsDir.length + 1));
  } else if (existsSync(join(repo, fragmentsDir))) {
    names = readdirSync(join(repo, fragmentsDir), { recursive: true, withFileTypes: true }).filter((e) => e.isFile())
      .map((e) => join(e.parentPath, e.name).slice(join(repo, fragmentsDir).length + 1).replaceAll('\\', '/'));
  }
  const exists = ref
    ? (path) => { try { git(repo, ['cat-file', '-e', `${ref}:${path}`]); return true; } catch { return false; } }
    : (path) => existsSync(join(repo, path));
  const fragments = []; const errors = [];
  for (const name of names.filter((n) => n !== '.gitkeep').sort()) {
    const path = `${fragmentsDir}/${name}`;
    const content = ref ? git(repo, ['show', `${ref}:${path}`]) : readFileSync(join(repo, path), 'utf8');
    const parsed = parseFragment(name, content, exists);
    errors.push(...parsed.errors.map((e) => `${path}: ${e}`));
    if (parsed.fragment) fragments.push({ ...parsed.fragment, path, content });
  }
  return { fragments, errors };
}

// ---------------------------------------------------------------------------------------------------------------
// Commits.

/** The commit that added changelog/README.md: the history up to it was written without fragments. */
function adoptionCommit(repo, to) {
  return git(repo, ['log', '--diff-filter=A', '--format=%H', to, '--', 'changelog/README.md']).split('\n').filter(Boolean).pop() ?? null;
}

function reviewedCommit(repo) {
  const file = join(repo, 'changelog', 'checked-from');
  const sha = existsSync(file) ? readFileSync(file, 'utf8').trim() : '';
  return /^[0-9a-f]{40}$/.test(sha) ? resolveCommit(repo, sha) : null;
}

function defaultExclusions(repo, to) {
  const refs = ['origin/develop', 'origin/main'];
  let branch = '';
  try { branch = git(repo, ['symbolic-ref', '--quiet', '--short', 'HEAD']).trim(); } catch { /* detached */ }
  if (branch !== 'develop' || resolveCommit(repo, to) !== resolveCommit(repo, 'HEAD')) refs.push('develop');
  return refs.filter((r) => resolveCommit(repo, r));
}

function needsFragment(subject, body) {
  const conventional = /^([a-z]+)(\([^)]*\))?(!)?:\s/i.exec(subject.replace(/^﻿/, ''));
  const breaking = Boolean(conventional && conventional[3]) || /^BREAKING[ -]CHANGE:/m.test(body);
  const needed = breaking || Boolean(conventional && /^(feat|fix|perf)$/i.test(conventional[1]));
  return { needed: needed && !/^Changelog:[ \t]*skip[ \t]*$/im.test(body), breaking };
}

/** Commits of `from..to` (or of `to` minus `exclude`) that need a fragment and do not bring one. */
export function missingFragments(repo, { from = null, to = 'HEAD', exclude = [] }) {
  const adopted = adoptionCommit(repo, to);
  const not = [...(from ? [from] : exclude), ...[adopted, reviewedCommit(repo)].filter(Boolean)];
  const raw = git(repo, ['log', '--no-merges', '--reverse', '--format=%H%x1f%s%x1f%b%x1e', to, ...(not.length ? ['--not', ...not] : []), '--']);
  const problems = [];
  for (const record of raw.split('\x1e').map((r) => r.replace(/^\r?\n/, '')).filter((r) => r.trim())) {
    const [sha, subject, body = ''] = record.split('\x1f');
    const { needed, breaking } = needsFragment(subject, body.replace(/\r/g, ''));
    if (!needed) continue;
    const touched = git(repo, ['diff-tree', '--root', '--no-commit-id', '--name-only', '--no-renames', '--diff-filter=AM', '-r', sha, '--', `${fragmentsDir}/`])
      .split('\n').filter((p) => p.endsWith('.md'));
    const commit = { sha, subject };
    if (touched.length === 0) problems.push({ ...commit, reason: 'no new or changed fragment' });
    else if (breaking && !touched.some((p) => /^type:\s*breaking\s*$/m.test(git(repo, ['show', `${sha}:${p}`])))) {
      problems.push({ ...commit, reason: 'a breaking change needs a fragment with "type: breaking"' });
    }
  }
  return problems;
}

export const commitLines = (problems) => problems.map((p) => `  ${p.sha.slice(0, 8)} ${p.subject}\n      ${p.reason}`).join('\n');

// ---------------------------------------------------------------------------------------------------------------
// Command line.

export async function mainWithGuard(argv, io) {
  // The maintainer repository also refuses internal wording here, instead of at release time.
  const internal = join(dirname(fileURLToPath(import.meta.url)), 'internal', 'changelog.mjs');
  if (!existsSync(internal)) return main(argv, io);
  const { findLeaks, loadLeakPatterns } = await import(pathToFileURL(internal).href);
  const patterns = loadLeakPatterns();
  return main(argv, io, (fragment) => findLeaks(`${fragment.scope}\n${fragment.text}`, patterns));
}

export function main(argv, io = { out: (t) => process.stdout.write(t), err: (t) => process.stderr.write(t) }, leaksOf = () => []) {
  const opts = {};
  for (let i = 0; i < argv.length; i += 2) {
    const name = /^--(from|to|repo)$/.exec(argv[i])?.[1];
    if (!name || i + 1 >= argv.length) { io.err('Usage: node scripts/check-changelog.mjs [--from <ref>] [--to <ref>] [--repo <dir>]\n'); return 2; }
    opts[name] = argv[i + 1];
  }
  const repo = resolve(opts.repo ?? join(dirname(fileURLToPath(import.meta.url)), '..'));
  try {
    const to = opts.to ?? 'HEAD';
    if (!resolveCommit(repo, to)) { io.err(`Not a git repository, or no commit "${to}": ${repo}\n`); return 2; }
    if (git(repo, ['rev-parse', '--is-shallow-repository']).trim() === 'true') { io.err('The clone is shallow; fetch the full history (CI: fetch-depth: 0).\n'); return 2; }
    const from = opts.from && resolveCommit(repo, opts.from);
    if (opts.from && !from) io.err(`--from ${opts.from} is not a commit here; checking the default range.\n`);
    const { fragments, errors } = readFragments(repo, opts.to ? to : null);
    for (const fragment of fragments) {
      const leaks = leaksOf(fragment);
      if (leaks.length > 0) errors.push(`${fragment.path}: internal wording, matches ${leaks.join('; ')}`);
    }
    const missing = missingFragments(repo, { from, to, exclude: from ? [] : defaultExclusions(repo, to) });
    if (errors.length > 0) io.err(`Malformed changelog fragments (format: changelog/README.md):\n${errors.map((e) => `  ${e}`).join('\n')}\n`);
    if (missing.length > 0) {
      io.err(`${missing.length} commit(s) need a changelog fragment:\n${commitLines(missing)}\n` +
        `Add ${fragmentsDir}/<slug>.md in the same commit (git commit --amend or a rebase), or, when nothing changes for a user, ` +
        'add the line "Changelog: skip" to the commit message.\n');
    }
    if (errors.length > 0 || missing.length > 0) return 1;
    io.out(`Changelog fragments are in order (${fragments.length} unreleased).\n`);
    return 0;
  } catch (e) { io.err(`${e.message}\n`); return 2; }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  // Not awaited at top level: the guard imports a module that imports this one.
  mainWithGuard(process.argv.slice(2)).then((code) => { process.exitCode = code; });
}
