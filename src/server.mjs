import fs from 'node:fs';
import fsp from 'node:fs/promises';
import http from 'node:http';
import path from 'node:path';

import { APP_NAME, APP_VERSION, PUBLIC_DIRECTORY, RATE_CARD_PATH, resolveConfiguration } from './config.mjs';
import { UsageDatabase } from './database.mjs';
import { loadRateCard } from './pricing.mjs';
import { PriceCatalog } from './catalog.mjs';
import { SessionScanner } from './scanner.mjs';
import { ClaudeLimitPoller } from './claude-limits.mjs';
import { AgyLimitPoller } from './agy-limits.mjs';
import { taskbarSnapshot } from './taskbar.mjs';
import { ServiceSettings } from './settings.mjs';
import { codexParser } from './parsers/codex.mjs';
import { claudeParser } from './parsers/claude.mjs';

const PARSERS = { codex: codexParser, claude: claudeParser };
const REFRESH_TIMEOUT_MS = 20_000;

const configuration = resolveConfiguration();
await fsp.mkdir(configuration.stateRoot, { recursive: true });
migrateLegacyPrices();
const catalog = new PriceCatalog(loadRateCard(RATE_CARD_PATH), path.join(configuration.stateRoot, 'price-overrides.json'));
const database = new UsageDatabase(configuration.databasePath, catalog.rateCard());
const settings = new ServiceSettings(path.join(configuration.stateRoot, 'settings.json'));
const eventClients = new Set();
let revision = 0;

const notifyClients = () => {
  revision += 1;
  const message = `event: update\ndata: ${JSON.stringify({ revision, at: new Date().toISOString() })}\n\n`;
  for (const response of eventClients) response.write(message);
};

const claudeLimits = new ClaudeLimitPoller({
  credentialsPath: configuration.claudeCredentialsPath,
  onChange: notifyClients,
});

const agyLimits = new AgyLimitPoller({
  activityPath: configuration.agyActivityPath,
  agyPath: configuration.agyExecutablePath,
  autoRenew: () => settings.get('agyAutoRenew'),
  onChange: notifyClients,
});

const scanners = configuration.sources.map(
  ({ provider, root }) =>
    new SessionScanner({
      parser: PARSERS[provider],
      root,
      lookbackDays: configuration.lookbackDays,
      database,
      onChange: (changedProvider) => {
        if (changedProvider === 'claude') claudeLimits.poke();
        notifyClients();
      },
    }),
);

// The service is ready once every provider finished its initial scan.
const serviceState = () => {
  const states = scanners.map((scanner) => scanner.snapshot().state);
  if (states.every((state) => state === 'watching')) return 'watching';
  if (states.includes('starting')) return 'starting';
  return states.includes('degraded') ? 'degraded' : states[0];
};

const taskbarResponse = () => ({
  ...taskbarSnapshot(database, { claude: claudeLimits.snapshot(), agy: agyLimits.snapshot() }, Date.now(), settings.snapshot()),
  state: serviceState(),
});

const server = http.createServer(async (request, response) => {
  try {
    const requestUrl = new URL(request.url || '/', `http://${configuration.host}:${configuration.port}`);
    if (requestUrl.pathname === '/api/settings') {
      if (request.method === 'GET') return sendJson(response, 200, settings.snapshot());
      if (request.method === 'PUT') {
        const origin = `http://${configuration.host}:${configuration.port}`;
        if ((request.headers.origin && request.headers.origin !== origin) || request.headers.host !== `${configuration.host}:${configuration.port}`) {
          return sendJson(response, 403, { error: 'Only local, same-origin settings updates are allowed.' });
        }
        if (!request.headers['content-type']?.startsWith('application/json')) return sendJson(response, 415, { error: 'Expected application/json.' });
        let changed;
        try {
          const chunks = []; let length = 0;
          for await (const chunk of request) {
            length += chunk.length;
            if (length > 16_000) return sendJson(response, 413, { error: 'Settings are too large.' });
            chunks.push(chunk);
          }
          changed = settings.update(JSON.parse(Buffer.concat(chunks).toString('utf8')));
        } catch (error) { return sendJson(response, 400, { error: error.message }); }
        // Turning renewal back on should not wait for the next poll to recover an expired login.
        if (changed.includes('agyAutoRenew') && settings.get('agyAutoRenew')) agyLimits.poll().catch((error) => console.error(error));
        notifyClients();
        return sendJson(response, 200, settings.snapshot());
      }
    }
    if (requestUrl.pathname === '/api/catalog') {
      if (request.method === 'GET') return sendJson(response, 200, catalog.snapshot(database.detectedModels()));
      if (request.method === 'PUT') {
        const origin = `http://${configuration.host}:${configuration.port}`;
        if ((request.headers.origin && request.headers.origin !== origin) || request.headers.host !== `${configuration.host}:${configuration.port}`) {
          return sendJson(response, 403, { error: 'Only local, same-origin catalog updates are allowed.' });
        }
        if (!request.headers['content-type']?.startsWith('application/json')) return sendJson(response, 415, { error: 'Expected application/json.' });
        try {
          const chunks = []; let length = 0;
          for await (const chunk of request) {
            length += chunk.length;
            if (length > 256_000) return sendJson(response, 413, { error: 'Catalog is too large.' });
            chunks.push(chunk);
          }
          const body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
          catalog.update(body.models, (next) => database.updateRateCard(next));
        } catch (error) { return sendJson(response, 400, { error: error.message }); }
        notifyClients();
        return sendJson(response, 200, catalog.snapshot(database.detectedModels()));
      }
    }
    if (request.method === 'GET' && requestUrl.pathname === '/api/taskbar') {
      return sendJson(response, 200, taskbarResponse());
    }
    if (request.method === 'GET' && requestUrl.pathname === '/api/limits') {
      return sendJson(response, 200, { claude: claudeLimits.snapshot(), codex: database.rateLimits('codex'), agy: agyLimits.snapshot() });
    }
    if (request.method === 'GET' && requestUrl.pathname === '/api/health') {
      return sendJson(response, 200, {
        app: APP_NAME,
        version: APP_VERSION,
        state: serviceState(),
        port: configuration.port,
        counts: database.counts(),
        scanners: scanners.map((scanner) => scanner.snapshot()),
        claudeLimits: { status: claudeLimits.snapshot().status, checkedAt: claudeLimits.snapshot().checkedAt },
        agyLimits: { status: agyLimits.snapshot().status, checkedAt: agyLimits.snapshot().checkedAt },
      });
    }
    if (request.method === 'GET' && requestUrl.pathname === '/api/turns') {
      return sendJson(response, 200, {
        revision,
        turns: database.listRootTurns({
          limit: requestUrl.searchParams.get('limit'),
          days: requestUrl.searchParams.get('days'),
          provider: requestUrl.searchParams.get('provider'),
        }),
      });
    }
    if (request.method === 'GET' && requestUrl.pathname === '/api/summary') {
      return sendJson(response, 200, database.summary(requestUrl.searchParams.get('days'), requestUrl.searchParams.get('provider')));
    }
    if (request.method === 'POST' && requestUrl.pathname === '/api/rescan') {
      for (const scanner of scanners) scanner.fullScan().catch((error) => console.error(error));
      claudeLimits.poll().catch((error) => console.error(error));
      agyLimits.poll().catch((error) => console.error(error));
      return sendJson(response, 202, { accepted: true });
    }
    if (request.method === 'POST' && requestUrl.pathname === '/api/refresh') {
      // Manual refresh from the taskbar: waits for local logs and plan usage so the
      // caller can show a loading state until fresh values are in.
      await withTimeout(Promise.allSettled([
        ...scanners.map((scanner) => scanner.fullScan()),
        claudeLimits.poll(),
        agyLimits.poll(),
      ]), REFRESH_TIMEOUT_MS);
      return sendJson(response, 200, taskbarResponse());
    }
    if (request.method === 'GET' && requestUrl.pathname === '/api/events') {
      response.writeHead(200, {
        'Content-Type': 'text/event-stream',
        'Cache-Control': 'no-cache, no-transform',
        Connection: 'keep-alive',
        'X-Content-Type-Options': 'nosniff',
      });
      response.write(`event: ready\ndata: ${JSON.stringify({ revision })}\n\n`);
      eventClients.add(response);
      request.on('close', () => eventClients.delete(response));
      return;
    }
    if (request.method === 'GET') return serveStatic(requestUrl.pathname, response);
    sendJson(response, 404, { error: 'Not found' });
  } catch (error) {
    console.error(error);
    sendJson(response, 500, { error: error instanceof Error ? error.message : String(error) });
  }
});

server.listen(configuration.port, configuration.host, () => {
  fs.writeFileSync(configuration.pidPath, String(process.pid), 'utf8');
  console.log(`Agent Usage Monitor ${APP_VERSION} listening on http://${configuration.host}:${configuration.port}`);
  for (const scanner of scanners) {
    scanner.start().catch((error) => console.error(`${scanner.provider} scanner startup failed:`, error));
  }
  claudeLimits.start();
  agyLimits.start();
});

const heartbeat = setInterval(() => {
  for (const response of eventClients) response.write(': heartbeat\n\n');
}, 20_000);
heartbeat.unref();

async function shutdown(signal) {
  console.log(`Received ${signal}; shutting down.`);
  clearInterval(heartbeat);
  claudeLimits.stop();
  agyLimits.stop();
  await Promise.all(scanners.map((scanner) => scanner.stop()));
  for (const response of eventClients) response.end();
  await new Promise((resolve) => server.close(resolve));
  database.close();
  try {
    await fsp.unlink(configuration.pidPath);
  } catch {}
  process.exit(0);
}

process.on('SIGINT', () => shutdown('SIGINT'));
process.on('SIGTERM', () => shutdown('SIGTERM'));

function migrateLegacyPrices() {
  const target = path.join(configuration.stateRoot, 'price-overrides.json');
  const legacy = path.join(configuration.legacyStateRoot, 'price-overrides.json');
  if (fs.existsSync(target) || !fs.existsSync(legacy)) return;
  try {
    fs.copyFileSync(legacy, target);
    console.log(`Copied custom model prices from ${legacy}.`);
  } catch (error) {
    console.error(`Could not copy legacy model prices: ${error.message}`);
  }
}

function withTimeout(promise, milliseconds) {
  let timer;
  const timeout = new Promise((resolve) => { timer = setTimeout(resolve, milliseconds); });
  return Promise.race([promise, timeout]).finally(() => clearTimeout(timer));
}

function sendJson(response, status, value) {
  const body = JSON.stringify(value);
  response.writeHead(status, {
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': Buffer.byteLength(body),
    'Cache-Control': 'no-store',
    'X-Content-Type-Options': 'nosniff',
  });
  response.end(body);
}

async function serveStatic(urlPath, response) {
  const relative = urlPath === '/' ? 'index.html' : decodeURIComponent(urlPath).replace(/^\/+/, '');
  const resolved = path.resolve(PUBLIC_DIRECTORY, relative);
  if (!resolved.startsWith(`${path.resolve(PUBLIC_DIRECTORY)}${path.sep}`) && resolved !== path.join(PUBLIC_DIRECTORY, 'index.html')) {
    return sendJson(response, 403, { error: 'Forbidden' });
  }
  try {
    const content = await fsp.readFile(resolved);
    response.writeHead(200, {
      'Content-Type': contentType(resolved),
      'Content-Length': content.length,
      'Cache-Control': resolved.endsWith('index.html') ? 'no-cache' : 'public, max-age=300',
      'X-Content-Type-Options': 'nosniff',
    });
    response.end(content);
  } catch (error) {
    if (error.code === 'ENOENT') return sendJson(response, 404, { error: 'Not found' });
    throw error;
  }
}

function contentType(filePath) {
  if (filePath.endsWith('.html')) return 'text/html; charset=utf-8';
  if (filePath.endsWith('.css')) return 'text/css; charset=utf-8';
  if (filePath.endsWith('.js')) return 'text/javascript; charset=utf-8';
  if (filePath.endsWith('.svg')) return 'image/svg+xml';
  return 'application/octet-stream';
}
