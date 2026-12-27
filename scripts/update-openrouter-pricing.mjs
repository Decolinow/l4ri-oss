#!/usr/bin/env node

/**
 * Refreshes the OpenRouter table of the pricing catalog from OpenRouter's public models API (no key needed).
 *
 *   node scripts/update-openrouter-pricing.mjs [--as-of YYYY-MM-DD] [--input models.json] [--output file] [--check]
 *
 * - Source: https://openrouter.ai/api/v1/models?output_modalities=all (every output modality, so embedding, image,
 *   audio and video models are present as well as chat models). With --input the script reads a saved copy of that
 *   response instead of calling the network (deterministic runs, tests).
 * - Output: Lari/Lari.AI.Core/Billing/Catalog/Data/openrouter.json (override with --output). The result is a pure
 *   function of the API response and the --as-of date: entries are sorted by id (ordinal), keys have a fixed order, and
 *   the only value that changes between two runs on identical input is `asOf` (default: today, UTC).
 * - --check does not write; it prints how many entries would change and exits with 1 when the file is out of date.
 *
 * Field mapping (OpenRouter quotes USD per token; the catalog stores USD per 1M tokens):
 *   pricing.prompt -> per_1m_input_tokens             pricing.completion -> per_1m_output_tokens
 *   pricing.input_cache_read -> per_1m_cache_read_tokens
 *   pricing.input_cache_write -> per_1m_cache_write_tokens (5 minute)   pricing.input_cache_write_1h -> per_1m_cache_write_1h_tokens
 *   pricing.image_token -> per_1m_image_input_tokens      pricing.image_output -> per_1m_image_output_tokens
 *   pricing.audio -> per_1m_audio_input_tokens             pricing.audio_output -> per_1m_audio_output_tokens
 *   pricing.image -> per_input_image (USD per input image)  pricing.request -> per_request (USD per request)
 *   pricing.overrides[] -> tiers (min_prompt_tokens, same fields as above)
 * Not recorded: web_search (a per-search fee), internal_reasoning (reasoning tokens are billed as output tokens),
 * input_audio_cache. Negative prices mean "variable" (routers such as openrouter/auto) and produce an `unverified`
 * entry without prices, never a price. A model whose prompt and completion are both 0 is `free`.
 */
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const repositoryRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const defaultOutput = path.join(repositoryRoot, 'Lari', 'Lari.AI.Core', 'Billing', 'Catalog', 'Data', 'openrouter.json');
const apiUrl = 'https://openrouter.ai/api/v1/models?output_modalities=all';
const docsUrl = 'https://openrouter.ai/docs/api/api-reference/models/get-models';

const fieldUnits = [
  ['prompt', 'per_1m_input_tokens'],
  ['completion', 'per_1m_output_tokens'],
  ['input_cache_read', 'per_1m_cache_read_tokens'],
  ['input_cache_write', 'per_1m_cache_write_tokens'],
  ['input_cache_write_1h', 'per_1m_cache_write_1h_tokens'],
  ['image_token', 'per_1m_image_input_tokens'],
  ['image_output', 'per_1m_image_output_tokens'],
  ['audio', 'per_1m_audio_input_tokens'],
  ['audio_output', 'per_1m_audio_output_tokens'],
];
const perUnitFields = [
  ['image', 'per_input_image'],
  ['request', 'per_request'],
];
const zeroAllowedUnits = new Set(['per_1m_cache_read_tokens', 'per_1m_cache_write_tokens', 'per_1m_cache_write_1h_tokens']);

function parseArguments(argv) {
  const options = { asOf: new Date().toISOString().slice(0, 10), input: null, output: defaultOutput, check: false };
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === '--as-of') options.asOf = argv[++i];
    else if (arg === '--input') options.input = argv[++i];
    else if (arg === '--output') options.output = path.resolve(argv[++i]);
    else if (arg === '--check') options.check = true;
    else throw new Error(`Unknown argument ${arg}`);
  }
  if (!/^\d{4}-\d{2}-\d{2}$/.test(options.asOf ?? '')) throw new Error('--as-of must be YYYY-MM-DD');
  return options;
}

// "0.0000025" (USD per token) -> 2.5 (USD per 1M tokens), without floating point noise.
function perMillion(value) {
  const number = Number(value);
  if (!Number.isFinite(number)) return null;
  return Number((number * 1_000_000).toPrecision(10));
}

function perUnit(value) {
  const number = Number(value);
  return Number.isFinite(number) ? Number(number.toPrecision(10)) : null;
}

function mapPrices(source, { allowZero }) {
  const prices = {};
  for (const [field, unit] of fieldUnits) {
    if (source[field] === undefined || source[field] === null) continue;
    const price = perMillion(source[field]);
    if (price === null || price < 0) continue;
    if (price === 0 && !allowZero && !zeroAllowedUnits.has(unit)) continue;
    prices[unit] = price;
  }
  for (const [field, unit] of perUnitFields) {
    if (source[field] === undefined || source[field] === null) continue;
    const price = perUnit(source[field]);
    if (price === null || price < 0) continue;
    if (price === 0 && !allowZero) continue;
    prices[unit] = price;
  }
  return orderPrices(prices);
}

const unitOrder = [...fieldUnits, ...perUnitFields].map(([, unit]) => unit);
function orderPrices(prices) {
  const ordered = {};
  for (const unit of unitOrder) if (unit in prices) ordered[unit] = prices[unit];
  return ordered;
}

function kindOf(model) {
  const outputs = model.architecture?.output_modalities ?? [];
  if (outputs.includes('embeddings')) return 'embedding';
  if (outputs.includes('text')) return 'chat';
  if (outputs.includes('image')) return 'image';
  if (outputs.includes('audio')) return 'speech';
  if (outputs.includes('speech')) return 'speech';
  if (outputs.includes('transcription')) return 'transcription';
  if (outputs.includes('video')) return 'video';
  return 'other';
}

function isVariable(pricing) {
  return Object.values(pricing).some((value) => typeof value === 'string' && value.trim().startsWith('-'));
}

function buildEntry(model, asOf) {
  const pricing = model.pricing ?? {};
  const kind = kindOf(model);
  const entry = { id: model.id, displayName: model.name ?? model.id, kind };
  const notes = [];
  if (model.expiration_date) notes.push(`Listed expiration ${model.expiration_date}`);

  if (isVariable(pricing)) {
    entry.status = 'unverified';
    entry.unverifiedReason = 'OpenRouter reports a variable price (router or auto-select model); the final price depends on the routed model.';
    entry.prices = {};
  } else {
    // Positive rates only: a zero is never taken as a price except for a token-priced model that is free in every unit.
    const positive = mapPrices(pricing, { allowZero: false });
    const hasPositive = Object.values(positive).some((value) => value > 0);
    // Only models OpenRouter names as free (":free" variants and the free router) are free; other zero-price rows
    // (for example media models billed outside the token fields) stay unverified instead of becoming a zero price.
    const free = !hasPositive
      && (model.id.endsWith(':free') || model.id === 'openrouter/free')
      && (kind === 'chat' || kind === 'embedding')
      && Number(pricing.prompt) === 0
      && Number(pricing.completion ?? 0) === 0;
    const prices = free ? mapPrices(pricing, { allowZero: true }) : positive;
    const hasInput = 'per_1m_input_tokens' in prices;
    const hasOutput = 'per_1m_output_tokens' in prices;
    const tokenPriced = kind === 'chat' ? hasInput && hasOutput : kind === 'embedding' ? hasInput : Object.keys(prices).length > 0;
    if (!tokenPriced) {
      entry.status = 'unverified';
      entry.unverifiedReason = kind === 'chat' || kind === 'embedding'
        ? 'OpenRouter publishes no complete token price for this model.'
        : 'The OpenRouter models API lists no positive price for this model (it is billed per unit outside the token fields); not treated as free.';
      entry.prices = {};
    } else {
      entry.status = 'verified';
      if (free) entry.free = true;
      entry.prices = prices;
      const tiers = (pricing.overrides ?? [])
        .filter((item) => Number.isInteger(item.min_prompt_tokens) && item.min_prompt_tokens >= 0)
        .map((item) => ({ minimumPromptTokens: item.min_prompt_tokens, prices: mapPrices(item, { allowZero: false }) }))
        .filter((item) => 'per_1m_input_tokens' in item.prices && 'per_1m_output_tokens' in item.prices)
        .sort((a, b) => a.minimumPromptTokens - b.minimumPromptTokens);
      if (tiers.length > 0) entry.tiers = tiers;
    }
  }
  entry.sourceUrl = docsUrl;
  if (notes.length > 0) entry.notes = notes.join('; ');
  // An unknown price says when it was found unknown.
  if (entry.status === 'unverified') entry.asOf = asOf;
  return entry;
}

function buildCatalog(response, asOf) {
  const seen = new Set();
  const entries = [];
  for (const model of response.data ?? []) {
    if (!model?.id || seen.has(model.id)) continue;
    seen.add(model.id);
    entries.push(buildEntry(model, asOf));
  }
  entries.sort((a, b) => (a.id < b.id ? -1 : a.id > b.id ? 1 : 0));
  return {
    schemaVersion: 1,
    provider: 'openrouter',
    aliases: [],
    asOf,
    currency: 'USD',
    sources: [apiUrl, docsUrl],
    notes: 'Generated by scripts/update-openrouter-pricing.mjs from the public OpenRouter models API. Prices are what OpenRouter lists per model; individual upstream providers behind a model can charge differently, and :free variants are rate limited. web_search fees and internal_reasoning are not recorded.',
    entries,
  };
}

async function loadResponse(options) {
  if (options.input) return JSON.parse(fs.readFileSync(options.input, 'utf8'));
  const response = await fetch(apiUrl, { headers: { Accept: 'application/json' } });
  if (!response.ok) throw new Error(`OpenRouter models API returned HTTP ${response.status}`);
  return response.json();
}

// Prices of per-unit models (video seconds, rerank searches, songs) and free media listings are not in the models API, so a
// maintainer confirms them on the model page by hand. Such an entry (verified, with its own model-page sourceUrl) is kept
// whenever the API still lists no usable price for the model; an entry the API now prices in tokens is regenerated.
function keepHandVerifiedEntries(catalog, outputPath) {
  if (!fs.existsSync(outputPath)) return;
  const existing = JSON.parse(fs.readFileSync(outputPath, 'utf8'));
  const kept = new Map(existing.entries
    .filter((entry) => entry.status === 'verified' && typeof entry.sourceUrl === 'string' && entry.sourceUrl !== docsUrl)
    .map((entry) => [entry.id, entry]));
  catalog.entries = catalog.entries.map((entry) => (entry.status === 'unverified' && kept.has(entry.id) ? kept.get(entry.id) : entry));
}

const options = parseArguments(process.argv.slice(2));
const response = await loadResponse(options);
if (!Array.isArray(response.data) || response.data.length === 0) throw new Error('The response contains no models; refusing to overwrite the catalog.');
const catalog = buildCatalog(response, options.asOf);
keepHandVerifiedEntries(catalog, options.output);
const text = `${JSON.stringify(catalog, null, 2)}\n`;

if (options.check) {
  const existing = fs.existsSync(options.output) ? JSON.parse(fs.readFileSync(options.output, 'utf8')) : { entries: [] };
  const strip = (value) => JSON.stringify({ ...value, asOf: undefined });
  const before = new Map(existing.entries.map((entry) => [entry.id, strip(entry)]));
  const after = new Map(catalog.entries.map((entry) => [entry.id, strip(entry)]));
  const added = [...after.keys()].filter((id) => !before.has(id)).length;
  const removed = [...before.keys()].filter((id) => !after.has(id)).length;
  const changed = [...after.keys()].filter((id) => before.has(id) && before.get(id) !== after.get(id)).length;
  console.log(`OpenRouter catalog: ${added} added, ${removed} removed, ${changed} changed.`);
  process.exit(added + removed + changed === 0 ? 0 : 1);
}

fs.mkdirSync(path.dirname(options.output), { recursive: true });
fs.writeFileSync(options.output, text, 'utf8');
const verified = catalog.entries.filter((entry) => entry.status === 'verified').length;
console.log(`Wrote ${catalog.entries.length} entries (${verified} verified) to ${path.relative(repositoryRoot, options.output)} as of ${options.asOf}.`);
