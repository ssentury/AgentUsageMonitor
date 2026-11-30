import assert from 'node:assert/strict';
import test from 'node:test';

import { AgyLimitPoller, NEEDS_AGY_MESSAGE, parseAgyQuota } from '../src/agy-limits.mjs';

const NOW = Date.parse('2026-11-30T04:00:00Z');
const SUMMARY = {
  groups: [{
    displayName: 'Claude and GPT models',
    buckets: [
      { bucketId: '3p-weekly', window: 'weekly', resetTime: '2026-12-05T05:48:34Z', remainingFraction: 0.75 },
      { bucketId: '3p-5h', window: '5h', remainingFraction: 1 },
    ],
  }],
};
const PER_MODEL = {
  buckets: [
    { modelId: 'claude-opus-5-5-high', resetTime: '2026-11-30T09:10:35Z', remainingFraction: 1 },
    { modelId: 'gemini-3-flash', resetTime: '2026-11-30T08:10:12Z', remainingFraction: 0.9 },
    { modelId: 'gemini-3.5-flash-lite', resetTime: '2026-11-30T08:10:12Z', remainingFraction: 0.95 },
    { modelId: 'tab_flash_lite_preview', remainingFraction: 1 },
  ],
};

test('agy quota summary maps to 5h/7d plan windows plus the tightest Gemini model quota', () => {
  assert.deepEqual(parseAgyQuota(SUMMARY, PER_MODEL, NOW), [
    { window: '5h', usedPercent: 0, windowMinutes: 300, resetsAt: null },
    { window: '7d', usedPercent: 25, windowMinutes: 10080, resetsAt: '2026-12-05T05:48:34.000Z' },
    { window: '5h Gemini', usedPercent: 10, windowMinutes: 300, resetsAt: '2026-11-30T08:10:12.000Z' },
  ]);
  assert.throws(() => parseAgyQuota({}, null, NOW));
});

test('agy poller sends the stored token, skips expired tokens, and keeps stale values', async () => {
  let token = { accessToken: 'agy-token', expiresAt: NOW + 3600_000 };
  const requests = [];
  const fetchImpl = async (url, options) => {
    requests.push(url);
    assert.equal(options.headers.Authorization, 'Bearer agy-token');
    assert.match(options.headers['User-Agent'], /^antigravity\//);
    return new Response(JSON.stringify(url.endsWith('Summary') ? SUMMARY : PER_MODEL), { status: 200 });
  };
  const poller = new AgyLimitPoller({ readToken: async () => token, fetchImpl, now: () => NOW, logger: { error() {} } });

  await poller.poll();
  assert.equal(poller.snapshot().status, 'ok');
  assert.equal(poller.snapshot().limits.length, 3);
  assert.deepEqual(requests.map((url) => url.split(':').at(-1)).sort(), ['retrieveUserQuota', 'retrieveUserQuotaSummary']);

  token = { accessToken: 'agy-token', expiresAt: NOW - 1 };
  await poller.poll();
  assert.equal(requests.length, 2, 'an expired token must not be sent');
  assert.equal(poller.snapshot().status, 'needs-cli');
  assert.equal(poller.snapshot().message, NEEDS_AGY_MESSAGE);
  assert.ok(poller.snapshot().limits.every((limit) => limit.stale));

  token = null;
  await poller.poll();
  assert.equal(poller.snapshot().status, 'needs-cli');
});

test('concurrent agy polls share one request', async () => {
  let release;
  const gate = new Promise((resolve) => { release = resolve; });
  let calls = 0;
  const fetchImpl = async (url) => {
    calls += 1;
    await gate;
    return new Response(JSON.stringify(url.endsWith('Summary') ? SUMMARY : PER_MODEL), { status: 200 });
  };
  const poller = new AgyLimitPoller({ readToken: async () => ({ accessToken: 'agy-token', expiresAt: NOW + 60_000 }), fetchImpl, now: () => NOW });
  const first = poller.poll();
  const second = poller.poll();
  assert.equal(first, second);
  release();
  await second;
  assert.equal(calls, 2);
  assert.equal(poller.snapshot().status, 'ok');
});
