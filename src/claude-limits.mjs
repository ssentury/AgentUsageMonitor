import fsp from 'node:fs/promises';

const USAGE_URL = 'https://api.anthropic.com/api/oauth/usage';
const ACTIVE_INTERVAL_MS = 60_000;
const IDLE_INTERVAL_MS = 300_000;
const MIN_POKE_INTERVAL_MS = 30_000;
const TICK_MS = 15_000;
const RATE_LIMIT_BASE_BACKOFF_MS = 120_000;
const RATE_LIMIT_MAX_BACKOFF_MS = 900_000;
const WINDOW_LABELS = { five_hour: '5h', seven_day: '7d', seven_day_opus: '7d Opus', seven_day_sonnet: '7d Sonnet' };
const WINDOW_MINUTES = { five_hour: 300, seven_day: 10080, seven_day_opus: 10080, seven_day_sonnet: 10080 };

export const NEEDS_CLI_MESSAGE =
  'Claude CLI login has expired. Run `claude` once in a terminal (or `claude auth login` if the refresh token also expired); usage percentages recover automatically.';

// Polls the (unofficial) Claude plan usage endpoint with the Claude Code CLI's OAuth token.
// The token is only read and sent to api.anthropic.com; it is never refreshed, logged, or stored.
export class ClaudeLimitPoller {
  constructor({ credentialsPath, fetchImpl = fetch, now = Date.now, onChange, logger = console }) {
    this.credentialsPath = credentialsPath;
    this.fetchImpl = fetchImpl;
    this.now = now;
    this.onChange = onChange;
    this.logger = logger;
    this.timer = null;
    this.inflight = null;
    this.lastPollAt = 0;
    this.lastActivityAt = 0;
    this.backoffUntil = 0;
    this.rateLimitStreak = 0;
    this.credentialsMtimeMs = null;
    this.state = { status: 'unknown', message: null, checkedAt: null, limits: [] };
  }

  start() {
    this.poll().catch((error) => this.logger.error(error));
    this.timer = setInterval(() => this.#tick().catch((error) => this.logger.error(error)), TICK_MS);
    this.timer.unref();
  }

  stop() {
    if (this.timer) clearInterval(this.timer);
    this.timer = null;
  }

  // Called when new Claude usage is ingested so percentages follow activity closely.
  poke() {
    this.lastActivityAt = this.now();
    if (this.now() - this.lastPollAt >= MIN_POKE_INTERVAL_MS) {
      this.poll().catch((error) => this.logger.error(error));
    }
  }

  snapshot() {
    return { ...this.state, limits: this.state.limits.map((limit) => ({ ...limit })) };
  }

  // Returns the in-flight request when one is running so callers can wait for fresh values.
  poll() {
    if (this.inflight) return this.inflight;
    if (this.now() < this.backoffUntil) return Promise.resolve();
    this.lastPollAt = this.now();
    this.inflight = (async () => {
      try {
        const next = await this.#fetchLimits();
        const changed = JSON.stringify({ ...next, checkedAt: null }) !== JSON.stringify({ ...this.state, checkedAt: null });
        this.state = { ...next, checkedAt: new Date(this.now()).toISOString() };
        if (changed) this.onChange?.();
      } finally {
        this.inflight = null;
      }
    })();
    return this.inflight;
  }

  async #tick() {
    // A refreshed credentials file (user ran the CLI) triggers an immediate retry.
    const mtimeMs = await fsp.stat(this.credentialsPath).then((stats) => stats.mtimeMs, () => null);
    const credentialsChanged = mtimeMs !== this.credentialsMtimeMs;
    this.credentialsMtimeMs = mtimeMs;
    if (credentialsChanged && this.state.status !== 'unknown' && this.state.status !== 'ok') return this.poll();
    const active = this.now() - this.lastActivityAt < 10 * 60_000;
    if (this.now() - this.lastPollAt >= (active ? ACTIVE_INTERVAL_MS : IDLE_INTERVAL_MS)) return this.poll();
  }

  async #fetchLimits() {
    let oauth;
    try {
      oauth = JSON.parse(await fsp.readFile(this.credentialsPath, 'utf8'))?.claudeAiOauth;
    } catch (error) {
      if (error.code !== 'ENOENT') this.logger.error(`Could not read Claude credentials: ${error.message}`);
      return needsCli(this.state.limits);
    }
    if (!oauth?.accessToken) return needsCli(this.state.limits);
    // Skip the request when the stored token is already known to be expired.
    if (Number.isFinite(oauth.expiresAt) && oauth.expiresAt <= this.now()) return needsCli(this.state.limits);

    let response;
    try {
      response = await this.fetchImpl(USAGE_URL, {
        headers: {
          Authorization: `Bearer ${oauth.accessToken}`,
          'anthropic-beta': 'oauth-2025-04-20',
          'User-Agent': 'agent-usage-monitor',
        },
        signal: AbortSignal.timeout(15_000),
      });
    } catch (error) {
      this.logger.error(`Claude usage request failed: ${error.message}`);
      return failure('Claude usage request failed (network).', this.state.limits);
    }
    if (response.status === 401 || response.status === 403) return needsCli(this.state.limits);
    if (response.status === 429) {
      // Back off instead of hammering a rate-limited endpoint: honor Retry-After, else double up to 15 min.
      this.rateLimitStreak += 1;
      const retryAfterMs = Number(response.headers?.get?.('retry-after')) * 1000;
      const delayMs = Number.isFinite(retryAfterMs) && retryAfterMs > 0
        ? retryAfterMs
        : Math.min(RATE_LIMIT_MAX_BACKOFF_MS, RATE_LIMIT_BASE_BACKOFF_MS * 2 ** (this.rateLimitStreak - 1));
      this.backoffUntil = this.now() + delayMs;
    }
    if (!response.ok) {
      this.logger.error(`Claude usage request returned HTTP ${response.status}.`);
      return failure(`Claude usage request returned HTTP ${response.status}.`, this.state.limits);
    }
    this.rateLimitStreak = 0;
    try {
      return { status: 'ok', message: null, limits: parseUsage(await response.json(), this.now()) };
    } catch (error) {
      this.logger.error(`Claude usage response could not be parsed: ${error.message}`);
      return failure('Claude usage response format changed.', this.state.limits);
    }
  }
}

// Model-specific windows label themselves: seven_day_fable -> "7d Fable", five_hour_x -> "5h X".
function windowLabel(key) {
  if (WINDOW_LABELS[key]) return WINDOW_LABELS[key];
  const match = key.match(/^(five_hour|seven_day)_(.+)$/);
  if (!match) return key;
  const model = match[2].split('_').map((part) => part.charAt(0).toUpperCase() + part.slice(1)).join(' ');
  return `${WINDOW_LABELS[match[1]]} ${model}`;
}

export function parseUsage(body, now = Date.now()) {
  if (!body || typeof body !== 'object') throw new Error('Expected a JSON object.');
  const limits = [];
  for (const [key, value] of Object.entries(body)) {
    if (!value || typeof value !== 'object') continue;
    // null means the window does not apply to this plan. Extra usage is kept even when switched
    // off (is_enabled false) so the card can say so.
    const extra = key === 'extra_usage';
    if (value.utilization == null && !extra) continue;
    const utilization = Number(value.utilization ?? 0);
    if (!Number.isFinite(utilization)) continue;
    const resetsAt = typeof value.resets_at === 'string' && !Number.isNaN(Date.parse(value.resets_at))
      ? new Date(value.resets_at).toISOString()
      : null;
    limits.push({
      window: windowLabel(key),
      usedPercent: resetsAt && Date.parse(resetsAt) <= now ? 0 : utilization,
      windowMinutes: WINDOW_MINUTES[key] || WINDOW_MINUTES[key.replace(/^(five_hour|seven_day)_.+$/, '$1')] || null,
      ...(extra && value.is_enabled === false ? { disabled: true } : {}),
      resetsAt,
    });
  }
  limits.push(...scopedLimits(body.limits, limits, now));
  if (!limits.length) throw new Error('No usage windows found.');
  // Extra usage is billed separately from the plan windows, so it comes after all of them.
  return [...limits.filter((limit) => limit.window !== 'extra_usage'), ...limits.filter((limit) => limit.window === 'extra_usage')];
}

// Model-scoped windows (for example Fable on Max) are reported only in the `limits` array:
// { kind: 'weekly_scoped', group: 'weekly', percent, resets_at, scope: { model: { display_name } } }.
// They become "7d Fable"; a label already taken by a top-level key is not repeated.
const SCOPED_GROUPS = { weekly: ['7d', 10080], session: ['5h', 300] };

function scopedLimits(entries, existing, now) {
  if (!Array.isArray(entries)) return [];
  const taken = new Set(existing.map((limit) => limit.window));
  const scoped = [];
  for (const entry of entries) {
    const model = entry?.scope?.model?.display_name;
    const group = SCOPED_GROUPS[entry?.group];
    const percent = Number(entry?.percent);
    if (!model || !group || entry.percent == null || !Number.isFinite(percent)) continue;
    const window = `${group[0]} ${model}`;
    if (taken.has(window)) continue;
    taken.add(window);
    const resetsAt = typeof entry.resets_at === 'string' && !Number.isNaN(Date.parse(entry.resets_at))
      ? new Date(entry.resets_at).toISOString()
      : null;
    scoped.push({ window, usedPercent: resetsAt && Date.parse(resetsAt) <= now ? 0 : percent, windowMinutes: group[1], resetsAt });
  }
  return scoped;
}

// Last known values are kept but marked stale so the taskbar can show why they stopped updating.
function needsCli(previous) {
  return { status: 'needs-cli', message: NEEDS_CLI_MESSAGE, limits: previous.map((limit) => ({ ...limit, stale: true })) };
}

function failure(message, previous) {
  return { status: 'error', message, limits: previous.map((limit) => ({ ...limit, stale: true })) };
}
