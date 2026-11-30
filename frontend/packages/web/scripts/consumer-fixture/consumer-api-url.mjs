import assert from 'node:assert/strict';

const scenario = process.argv[2];
if (scenario === 'runtime-precedence') {
  process.env.REACT_APP_API_URL = 'https://build.example/api///';
  globalThis.window = { __LARI_CONFIG__: { apiUrl: 'https://runtime.example/api///' } };
} else if (scenario === 'build-environment') {
  delete globalThis.window;
  process.env.REACT_APP_API_URL = 'https://build.example/api///';
} else if (scenario === 'default-fallback') {
  delete globalThis.window;
  delete process.env.REACT_APP_API_URL;
} else {
  throw new Error(`Unknown API URL scenario: ${scenario}`);
}

const { getApiBaseUrl } = await import('@lari/web/sdk');
const expected = scenario === 'runtime-precedence'
  ? 'https://runtime.example/api'
  : scenario === 'build-environment'
    ? 'https://build.example/api'
    : 'https://localhost:7288';

assert.equal(getApiBaseUrl(), expected);
