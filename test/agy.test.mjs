import assert from 'node:assert/strict';
import test from 'node:test';

import { AgyLimitPoller, EXPIRED_AGY_MESSAGE, NEEDS_AGY_MESSAGE, parseAgyQuota } from '../src/agy-limits.mjs';

const NOW = Date.parse('2026-11-30T04:00:00Z');
// Shape returned by retrieveUserQuotaSummary to Antigravity 2.x clients.
const SUMMARY = {
  groups: [
    {
      displayName: 'Claude and GPT models',
      buckets: [
        { bucketId: '3p-weekly', window: 'weekly', resetTime: '2026-12-05T05:48:34Z', remainingFraction: 0.75 },
        { bucketId: '3p-5h', window: '5h', remainingFraction: 1 },
      ],
    },
    {
      displayName: 'Gemini Models',
      buckets: [
        { window: 'weekly', resetTime: '2026-12-05T00:00:00Z', remainingFraction: 0.98582554 },
        { window: '5h', resetTime: '2026-11-30T08:10:12Z', remainingFraction: 0.9 },
      ],
    },
  ],
};

test('agy Gemini quota group becomes the main 5h/7d windows, other groups follow', () => {
  assert.deepEqual(parseAgyQuota(SUMMARY, NOW), [
    { window: '5h', usedPercent: 10, windowMinutes: 300, resetsAt: '2026-11-30T08:10:12.000Z' },
    { window: '7d', usedPercent: 1.4, windowMinutes: 10080, resetsAt: '2026-12-05T00:00:00.000Z' },
    { window: '5h Claude/GPT', usedPercent: 0, windowMinutes: 300, resetsAt: null },
    { window: '7d Claude/GPT', usedPercent: 25, windowMinutes: 10080, resetsAt: '2026-12-05T05:48:34.000Z' },
  ]);
  // Without a Gemini group (older clients), the first group is the main one.
  assert.deepEqual(parseAgyQuota({ groups: [SUMMARY.groups[0]] }, NOW).map((limit) => limit.window), ['5h', '7d']);
  assert.throws(() => parseAgyQuota({}, NOW));
});

test('agy poller identifies as the installed IDE, skips expired tokens, and keeps stale values', async () => {
  let token = { accessToken: 'agy-token', expiresAt: NOW + 3600_000, clientVersion: '2.36.0' };
  const requests = [];
  const fetchImpl = async (url, options) => {
    requests.push(url);
    assert.equal(options.headers.Authorization, 'Bearer agy-token');
    assert.equal(options.headers['User-Agent'], 'antigravity/2.36.0 windows/amd64');
    return new Response(JSON.stringify(SUMMARY), { status: 200 });
  };
  const poller = new AgyLimitPoller({ readToken: async () => token, fetchImpl, now: () => NOW, logger: { error() {} } });

  await poller.poll();
  assert.equal(poller.snapshot().status, 'ok');
  assert.equal(poller.snapshot().limits.length, 4);
  assert.deepEqual(requests.map((url) => url.split(':').at(-1)), ['retrieveUserQuotaSummary']);

  token = { accessToken: 'agy-token', expiresAt: NOW - 1 };
  await poller.poll();
  assert.equal(requests.length, 1, 'an expired token must not be sent');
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
  const fetchImpl = async () => {
    calls += 1;
    await gate;
    return new Response(JSON.stringify(SUMMARY), { status: 200 });
  };
  const poller = new AgyLimitPoller({ readToken: async () => ({ accessToken: 'agy-token', expiresAt: NOW + 60_000 }), fetchImpl, now: () => NOW });
  const first = poller.poll();
  const second = poller.poll();
  assert.equal(first, second);
  release();
  await second;
  assert.equal(calls, 1);
  assert.equal(poller.snapshot().status, 'ok');
});

test('agy poller runs agy to refresh an expiring token, at most every ten minutes', async () => {
  let now = NOW;
  let token = { accessToken: 'old-token', expiresAt: NOW + 5_000 };
  let renewals = 0;
  let renewWorks = true;
  const sent = [];
  const poller = new AgyLimitPoller({
    readToken: async () => token,
    renewToken: async () => {
      renewals += 1;
      if (renewWorks) token = { accessToken: 'new-token', expiresAt: now + 3600_000 };
      return renewWorks;
    },
    fetchImpl: async (url, options) => {
      sent.push(options.headers.Authorization);
      return new Response(JSON.stringify(SUMMARY), { status: 200 });
    },
    now: () => now,
    logger: { error() {} },
  });

  await poller.poll();
  assert.equal(renewals, 1);
  assert.deepEqual(sent, ['Bearer new-token']);
  assert.equal(poller.snapshot().status, 'ok');

  // A fresh token is used as is.
  now += 60_000;
  await poller.poll();
  assert.equal(renewals, 1);

  // When agy cannot refresh, an expired token is not sent and the retry waits ten minutes.
  renewWorks = false;
  now = token.expiresAt + 1;
  await poller.poll();
  assert.equal(renewals, 2);
  assert.equal(sent.length, 2);
  assert.equal(poller.snapshot().status, 'needs-cli');
  now += 60_000;
  await poller.poll();
  assert.equal(renewals, 2);
  now += 10 * 60_000;
  renewWorks = true;
  await poller.poll();
  assert.equal(renewals, 3);
  assert.equal(poller.snapshot().status, 'ok');
});

test('agy poller leaves an expiring token alone when auto-renew is off', async () => {
  let autoRenew = false;
  let renewals = 0;
  let sent = 0;
  const poller = new AgyLimitPoller({
    readToken: async () => ({ accessToken: 'old-token', expiresAt: NOW - 1 }),
    renewToken: async () => { renewals += 1; return false; },
    autoRenew: () => autoRenew,
    fetchImpl: async () => { sent += 1; return new Response(JSON.stringify(SUMMARY), { status: 200 }); },
    now: () => NOW,
    logger: { error() {} },
  });

  await poller.poll();
  assert.equal(renewals, 0);
  assert.equal(sent, 0);
  assert.equal(poller.snapshot().status, 'needs-cli');
  assert.equal(poller.snapshot().message, EXPIRED_AGY_MESSAGE);

  autoRenew = true;
  await poller.poll();
  assert.equal(renewals, 1);
  assert.equal(poller.snapshot().message, NEEDS_AGY_MESSAGE);
});
