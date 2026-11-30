// Deterministic text for the long-input scenarios: numbered filler lines with 'needle' facts at known line numbers.

const WORDS = ['harbor', 'lantern', 'meadow', 'copper', 'orbit', 'violet', 'granite', 'ribbon', 'summit', 'cobalt', 'thistle', 'anchor', 'marble', 'ember', 'juniper', 'quartz', 'saddle', 'willow', 'tundra', 'velvet'];

/** A small linear congruential generator: the same seed always gives the same text. */
function lcg(seed) {
  let state = seed >>> 0;
  return () => {
    state = (Math.imul(state, 1664525) + 1013904223) >>> 0;
    return state / 2 ** 32;
  };
}

/**
 * Builds `lineCount` lines of about 64 characters ("Line 0001 ..."); `needles` maps a 1-based line number to the text
 * that replaces the filler of that line. Returns { text, lines, needles }.
 */
export function buildNeedleText({ lineCount = 600, needles, seed = 20261125 }) {
  const random = lcg(seed);
  const lines = [];
  for (let n = 1; n <= lineCount; n++) {
    const label = `Line ${String(n).padStart(4, '0')} `;
    let body = needles[n];
    if (!body) {
      const words = [];
      while (label.length + words.join(' ').length < 58) words.push(WORDS[Math.floor(random() * WORDS.length)]);
      body = words.join(' ');
    }
    lines.push(label + body);
  }
  return { text: lines.join('\n'), lines, needles };
}
