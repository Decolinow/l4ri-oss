// The small, stable corpus of the ranking scenarios (base data `lari-demo-ranking`): seven tiny documents with distinct vocabulary, a
// gold passage for each question, and a pair of near-identical documents that differ only in their importance. The text is made of
// plain words that both a real embedding model and the offline hashed-word embeddings of local-echo place close to the matching
// question, so the scenarios can assert the gold passage within the first three results on either; they never assert a score.
// Pure data and checks (no network). Unit-tested in scripts/tests/real-tests-policies.test.mjs.

/** The documents: title, file name, importance (1 to 5, the upload field) and the text. */
export const RANKING_DOCS = [
  { key: 'refund', title: 'Refund window', fileName: 'refund-window.md', importance: 3, content: '# Refund window\n\nCustomers can request a refund within thirty days of the purchase. After thirty days the refund window is closed and no refund is paid.\n' },
  { key: 'shipping', title: 'Shipping times', fileName: 'shipping-times.md', importance: 3, content: '# Shipping times\n\nStandard shipping takes five business days. Express shipping takes two business days and costs extra.\n' },
  { key: 'password', title: 'Password reset', fileName: 'password-reset.md', importance: 3, content: '# Password reset\n\nTo reset a forgotten password open the account page and choose reset password. A reset link is emailed to the address of the account.\n' },
  { key: 'retention', title: 'Ticket retention', fileName: 'ticket-retention.md', importance: 3, content: '# Ticket retention\n\nSupport tickets are kept for ninety days and are then deleted. Chat transcripts are kept for sixty days.\n' },
  { key: 'warranty', title: 'Hardware warranty', fileName: 'hardware-warranty.md', importance: 3, content: '# Hardware warranty\n\nHardware carries a two year warranty. The warranty does not cover water damage or a broken screen.\n' },
  { key: 'escalation-primary', title: 'Billing escalation (primary)', fileName: 'billing-escalation-primary.md', importance: 5, content: '# Billing escalation\n\nFor urgent billing problems call the billing escalation desk by phone.\n' },
  { key: 'escalation-archive', title: 'Billing escalation (archive)', fileName: 'billing-escalation-archive.md', importance: 1, content: '# Billing escalation\n\nFor urgent billing problems write to the billing escalation desk by email.\n' }
];

/** Gold questions: the document that answers each one and the fact its text states. */
export const RANKING_QUESTIONS = [
  { id: 'refund-days', question: 'How many days do customers have to request a refund after the purchase?', gold: 'Refund window', fact: 'thirty days' },
  { id: 'express-shipping', question: 'How long does express shipping take in business days?', gold: 'Shipping times', fact: 'two business days' },
  { id: 'reset-password', question: 'How do I reset a forgotten password of my account?', gold: 'Password reset', fact: 'reset link is emailed' },
  { id: 'warranty-length', question: 'How long is the warranty of the hardware and what does it not cover?', gold: 'Hardware warranty', fact: 'two year warranty' }
];

/** The question that the near-identical pair answers equally well: only the importance of the two documents tells them apart. */
export const IMPORTANCE_QUESTION = { question: 'Which desk handles urgent billing problems for escalation?', winner: 'Billing escalation (primary)', loser: 'Billing escalation (archive)' };

/** The hybrid search settings of the base collection: vector only, five results, no floor. A scenario that changes them puts this back. */
export const RANKING_HYBRID = { vectorEnabled: true, keywordEnabled: false, graphEnabled: false, maxResults: 7, minScore: null };

/** The documents in the shape the fixture engine hashes and uploads: { title, fileName, content, importance }. */
export const rankingDocuments = () => RANKING_DOCS.map((doc) => ({ title: doc.title, fileName: doc.fileName, content: doc.content, importance: doc.importance }));

/** Problems of the corpus itself (an empty list means it is sound): every gold document exists, every fact is in its document. */
export function validateRankingCorpus() {
  const problems = [];
  const titles = RANKING_DOCS.map((doc) => doc.title);
  if (new Set(titles).size !== titles.length) problems.push('two documents share a title');
  const files = RANKING_DOCS.map((doc) => doc.fileName);
  if (new Set(files).size !== files.length) problems.push('two documents share a file name');
  const contents = RANKING_DOCS.map((doc) => doc.content);
  if (new Set(contents).size !== contents.length) problems.push('two documents have identical content (the upload route would treat the second as a duplicate)');
  for (const doc of RANKING_DOCS) if (!(doc.importance >= 1 && doc.importance <= 5)) problems.push(`'${doc.title}' has an importance outside 1 to 5`);
  for (const question of RANKING_QUESTIONS) {
    const doc = RANKING_DOCS.find((entry) => entry.title === question.gold);
    if (!doc) problems.push(`the gold document '${question.gold}' of ${question.id} does not exist`);
    else if (!doc.content.toLowerCase().includes(question.fact.toLowerCase())) problems.push(`'${question.gold}' does not state '${question.fact}'`);
  }
  const pair = [IMPORTANCE_QUESTION.winner, IMPORTANCE_QUESTION.loser].map((title) => RANKING_DOCS.find((doc) => doc.title === title));
  if (pair.some((doc) => !doc)) problems.push('the importance pair is missing');
  else if (!(pair[0].importance > pair[1].importance)) problems.push('the winner of the importance pair must have the higher importance');
  return problems;
}

// ---- queries of the search-mode scenarios (retrieval-policy.keyword-modes, .reranker, .graph-modes) --------------------------------------
// A keyword source needs exact words and a graph source (a substring match of the whole query on the chunk text) needs a verbatim phrase,
// so these differ from the natural-language questions above.

/** Words that occur in the gold document: the keyword source must put it in the first two. */
export const KEYWORD_QUESTION = { question: 'refund window thirty days purchase', gold: 'Refund window' };

/** Words that occur in no document: the keyword source returns nothing, a vector search still returns its nearest chunks. */
export const NONSENSE_QUESTION = 'zqxjv wpltk';

/** A phrase copied from one document: the graph source finds that chunk by substring. */
export const GRAPH_PHRASE = { phrase: 'forgotten password', gold: 'Password reset' };

/** Problems of these queries against the corpus (an empty list means they are sound). */
export function validateSearchModeQueries() {
  const problems = [];
  const doc = (title) => RANKING_DOCS.find((entry) => entry.title === title);
  const lower = (text) => text.toLowerCase();
  if (!doc(KEYWORD_QUESTION.gold)) problems.push('the keyword gold document is missing');
  else for (const word of KEYWORD_QUESTION.question.split(' ')) if (!lower(doc(KEYWORD_QUESTION.gold).content).includes(word)) problems.push(`the keyword gold document does not contain '${word}'`);
  for (const word of NONSENSE_QUESTION.split(' ')) if (RANKING_DOCS.some((entry) => lower(entry.content).includes(word))) problems.push(`the nonsense word '${word}' occurs in a document`);
  if (!doc(GRAPH_PHRASE.gold) || !doc(GRAPH_PHRASE.gold).content.includes(GRAPH_PHRASE.phrase)) problems.push('the graph phrase is not verbatim in its document');
  if (RANKING_DOCS.filter((entry) => entry.content.includes(GRAPH_PHRASE.phrase)).length !== 1) problems.push('the graph phrase must occur in exactly one document');
  return problems;
}
