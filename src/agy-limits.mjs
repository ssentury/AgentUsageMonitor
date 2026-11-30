import { execFile } from 'node:child_process';
import fsp from 'node:fs/promises';
import os from 'node:os';

const BASE_URL = 'https://daily-cloudcode-pa.googleapis.com/v1internal:';
const CREDENTIAL_TARGET = 'gemini:antigravity';
const ACTIVE_INTERVAL_MS = 60_000;
const IDLE_INTERVAL_MS = 300_000;
const MIN_POKE_INTERVAL_MS = 30_000;
const TICK_MS = 15_000;
const RATE_LIMIT_BACKOFF_MS = 300_000;
// agy's token lasts about an hour, and agy refreshes it only once it is (almost) expired, so the
// monitor runs `agy models` (no model quota) when it sees an expiring token; at most once per
// RENEW_MIN_INTERVAL_MS. agy's OAuth client treats tokens as expired 10 s early.
const RENEW_AHEAD_MS = 10_000;
const RENEW_MIN_INTERVAL_MS = 10 * 60_000;
const BUCKET_WINDOWS = { '5h': '5h', weekly: '7d' };
const WINDOW_MINUTES = { '5h': 300, '7d': 10080 };

export const NEEDS_AGY_MESSAGE =
  'AGY 로그인 토큰이 만료되었고 자동 갱신(agy models)도 실패했습니다. 터미널에서 agy를 실행해 로그인 상태를 확인하세요.';
export const EXPIRED_AGY_MESSAGE =
  'AGY 로그인 토큰이 만료되었습니다(자동 갱신 꺼짐). agy를 한 번 실행하면 다시 읽습니다.';

// Reads agy's OAuth access token from Windows Credential Manager. Only the access token and its
// expiry leave the PowerShell process; the refresh token is never read into this service.
const READ_TOKEN_SCRIPT = `
$ErrorActionPreference = 'Stop'
Add-Type -Namespace AgentUsage -Name Cred -MemberDefinition @'
[DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
public static extern bool CredRead(string target, int type, int flags, out IntPtr cred);
[DllImport("advapi32.dll")] public static extern void CredFree(IntPtr cred);
[StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
public struct CREDENTIAL { public int Flags; public int Type; public string TargetName; public string Comment; public long LastWritten; public int CredentialBlobSize; public IntPtr CredentialBlob; public int Persist; public int AttributeCount; public IntPtr Attributes; public string TargetAlias; public string UserName; }
'@
$pointer = [IntPtr]::Zero
if (-not [AgentUsage.Cred]::CredRead('${CREDENTIAL_TARGET}', 1, 0, [ref]$pointer)) { exit 3 }
try {
  $credential = [Runtime.InteropServices.Marshal]::PtrToStructure($pointer, [type][AgentUsage.Cred+CREDENTIAL])
  $bytes = New-Object byte[] $credential.CredentialBlobSize
  [Runtime.InteropServices.Marshal]::Copy($credential.CredentialBlob, $bytes, 0, $credential.CredentialBlobSize)
} finally { [AgentUsage.Cred]::CredFree($pointer) }
$token = ([Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json).token
$ide = Join-Path $env:LOCALAPPDATA 'Programs\\antigravity\\Antigravity.exe'
$version = if (Test-Path -LiteralPath $ide) { (Get-Item -LiteralPath $ide).VersionInfo.FileVersion } else { $null }
@{ accessToken = $token.access_token; expiry = [string]$token.expiry; clientVersion = $version } | ConvertTo-Json -Compress
`;

// The quota service only reports the "Gemini Models" group to Antigravity clients 2.x and later
// (the agy CLI itself reports 1.x), so requests identify as the installed Antigravity IDE.
const FALLBACK_CLIENT_VERSION = '2.36.0';

export function readAgyToken() {
  if (process.platform !== 'win32') return Promise.resolve(null);
  const encoded = Buffer.from(READ_TOKEN_SCRIPT, 'utf16le').toString('base64');
  return new Promise((resolve, reject) => {
    execFile('powershell.exe', ['-NoProfile', '-NonInteractive', '-EncodedCommand', encoded], { windowsHide: true, timeout: 20_000 }, (error, stdout) => {
      if (error?.code === 3) return resolve(null);
      if (error) return reject(new Error(`Could not read the agy credential (${error.code ?? error.message}).`));
      try {
        const parsed = JSON.parse(stdout);
        resolve(parsed?.accessToken
          ? { accessToken: parsed.accessToken, expiresAt: Date.parse(parsed.expiry), clientVersion: parsed.clientVersion || null }
          : null);
      } catch {
        reject(new Error('The agy credential has an unexpected format.'));
      }
    });
  });
}

// Runs `agy models` so agy refreshes the token it keeps in Credential Manager. The monitor never
// touches the refresh token itself; agy does the refresh and writes its own credential.
export function renewAgyToken(agyPath) {
  if (process.platform !== 'win32' || !agyPath) return Promise.resolve(false);
  return new Promise((resolve) => {
    execFile(agyPath, ['models'], { cwd: os.homedir(), windowsHide: true, timeout: 60_000 }, (error) => resolve(!error));
  });
}

// Polls Antigravity (agy) plan usage with the token agy keeps in Windows Credential Manager.
// The token is only read and sent to Google's Antigravity endpoint; it is never refreshed, logged, or stored.
export class AgyLimitPoller {
  constructor({ readToken = readAgyToken, agyPath, renewToken = () => renewAgyToken(agyPath), autoRenew = () => true, activityPath, fetchImpl = fetch, now = Date.now, onChange, logger = console }) {
    this.readToken = readToken;
    this.renewToken = renewToken;
    this.autoRenew = autoRenew;
    this.lastRenewAt = -Infinity;
    this.activityPath = activityPath;
    this.fetchImpl = fetchImpl;
    this.now = now;
    this.onChange = onChange;
    this.logger = logger;
    this.timer = null;
    this.inflight = null;
    this.lastPollAt = 0;
    this.lastActivityAt = 0;
    this.activityMtimeMs = null;
    this.backoffUntil = 0;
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
    // agy writes its log while it runs (and refreshes its token then), so log activity
    // means fresher usage and, after an expiry, a usable token again.
    const mtimeMs = this.activityPath
      ? await fsp.stat(this.activityPath).then((stats) => stats.mtimeMs, () => null)
      : null;
    const activity = this.activityMtimeMs !== null && mtimeMs !== this.activityMtimeMs;
    this.activityMtimeMs = mtimeMs;
    if (activity) {
      this.lastActivityAt = this.now();
      if (this.now() - this.lastPollAt >= MIN_POKE_INTERVAL_MS || this.state.status !== 'ok') return this.poll();
    }
    const active = this.now() - this.lastActivityAt < 10 * 60_000;
    if (this.now() - this.lastPollAt >= (active ? ACTIVE_INTERVAL_MS : IDLE_INTERVAL_MS)) return this.poll();
  }

  // Asks agy to refresh its login, then reads the token again. Returns the old token if that fails.
  async #renew(token) {
    if (this.now() - this.lastRenewAt < RENEW_MIN_INTERVAL_MS) return token;
    this.lastRenewAt = this.now();
    try {
      if (!(await this.renewToken())) {
        this.logger.error('agy could not refresh its login (agy models failed).');
        return token;
      }
      return (await this.readToken()) || token;
    } catch (error) {
      this.logger.error(`agy login refresh failed: ${error.message}`);
      return token;
    }
  }

  async #fetchLimits() {
    let token;
    try {
      token = await this.readToken();
    } catch (error) {
      this.logger.error(error.message);
      return failure('AGY 자격 증명을 읽지 못했습니다.', this.state.limits);
    }
    if (!token) return needsAgy('agy 로그인 정보가 없습니다. 터미널에서 agy를 실행해 로그인하세요.', this.state.limits);
    const renew = this.autoRenew();
    if (renew && Number.isFinite(token.expiresAt) && token.expiresAt - RENEW_AHEAD_MS <= this.now()) token = await this.#renew(token);
    // An expired token is never sent.
    if (Number.isFinite(token.expiresAt) && token.expiresAt <= this.now()) {
      return needsAgy(renew ? NEEDS_AGY_MESSAGE : EXPIRED_AGY_MESSAGE, this.state.limits);
    }

    const userAgent = `antigravity/${token.clientVersion || FALLBACK_CLIENT_VERSION} windows/amd64`;
    let summary;
    try {
      summary = await this.fetchImpl(`${BASE_URL}retrieveUserQuotaSummary`, {
        method: 'POST',
        headers: { Authorization: `Bearer ${token.accessToken}`, 'Content-Type': 'application/json', 'User-Agent': userAgent },
        body: '{}',
        signal: AbortSignal.timeout(15_000),
      });
    } catch (error) {
      this.logger.error(`AGY usage request failed: ${error.message}`);
      return failure('AGY 사용량 요청이 실패했습니다(네트워크).', this.state.limits);
    }
    if (summary.status === 401) return needsAgy(NEEDS_AGY_MESSAGE, this.state.limits);
    if (summary.status === 429) this.backoffUntil = this.now() + RATE_LIMIT_BACKOFF_MS;
    if (!summary.ok) {
      this.logger.error(`AGY usage request returned HTTP ${summary.status}.`);
      return failure(`AGY 사용량 요청이 HTTP ${summary.status}을 반환했습니다.`, this.state.limits);
    }
    try {
      return { status: 'ok', message: null, limits: parseAgyQuota(await summary.json(), this.now()) };
    } catch (error) {
      this.logger.error(`AGY usage response could not be parsed: ${error.message}`);
      return failure('AGY 사용량 응답 형식이 바뀌었습니다.', this.state.limits);
    }
  }
}

// Each summary group (e.g. "Gemini Models", "Claude and GPT models") has a shared 5h and weekly limit.
// The Gemini group, the one agy is mainly used with, becomes the plain 5h/7d windows (or the first
// group if there is none); other groups follow, suffixed with a short name such as "7d Claude/GPT".
export function parseAgyQuota(summary, now = Date.now()) {
  if (!summary || !Array.isArray(summary.groups)) throw new Error('Expected quota groups.');
  const groups = summary.groups.filter((group) => Array.isArray(group?.buckets));
  const mainIndex = Math.max(0, groups.findIndex((group) => /gemini/i.test(group.displayName || '')));
  const ordered = [groups[mainIndex], ...groups.filter((_, index) => index !== mainIndex)].filter(Boolean);
  const limits = [];
  ordered.forEach((group, index) => {
    const suffix = index === 0 ? '' : ` ${shortGroupName(group.displayName, index)}`;
    // Buckets come weekly-first; keep 5h first like the other providers.
    const buckets = [...group.buckets].sort((left, right) => (left?.window === '5h' ? 0 : 1) - (right?.window === '5h' ? 0 : 1));
    for (const bucket of buckets) {
      const window = BUCKET_WINDOWS[bucket?.window] || bucket?.window;
      const remaining = Number(bucket?.remainingFraction);
      if (!window || !Number.isFinite(remaining)) continue;
      limits.push(limit(window + suffix, remaining, bucket.resetTime, WINDOW_MINUTES[window], now));
    }
  });
  if (!limits.length) throw new Error('No quota buckets found.');
  return limits;
}

function shortGroupName(name, index) {
  if (/claude|gpt/i.test(name || '')) return 'Claude/GPT';
  if (/gemini/i.test(name || '')) return 'Gemini';
  return name || String(index + 1);
}

function limit(window, remainingFraction, resetTime, windowMinutes, now) {
  const resetsAt = typeof resetTime === 'string' && !Number.isNaN(Date.parse(resetTime)) ? new Date(resetTime).toISOString() : null;
  const usedPercent = Math.max(0, Math.min(100, Math.round((1 - remainingFraction) * 1000) / 10));
  return {
    window,
    usedPercent: resetsAt && Date.parse(resetsAt) <= now ? 0 : usedPercent,
    windowMinutes: windowMinutes || null,
    resetsAt,
  };
}

// Last known values are kept but marked stale so the taskbar can show why they stopped updating.
function needsAgy(message, previous) {
  return { status: 'needs-cli', message, limits: previous.map((item) => ({ ...item, stale: true })) };
}

function failure(message, previous) {
  return { status: 'error', message, limits: previous.map((item) => ({ ...item, stale: true })) };
}
