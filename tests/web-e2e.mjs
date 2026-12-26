// Optional browser smoke test for Waypoint Web (Edge headless + CDP). Not part of dotnet test.
// Usage:
//   WAYPOINT_WEB_URL=http://127.0.0.1:8787 WAYPOINT_WEB_PASSWORD=... node tests/web-e2e.mjs
// Optional env: WAYPOINT_WEB_USER (default admin), WAYPOINT_EDGE (path to msedge.exe).
import { spawn } from 'node:child_process';
import { mkdtempSync, rmSync, existsSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';

const base = (process.env.WAYPOINT_WEB_URL ?? 'http://127.0.0.1:8787').replace(/\/$/, '');
const user = process.env.WAYPOINT_WEB_USER ?? 'admin';
const password = process.env.WAYPOINT_WEB_PASSWORD;
if (!password) {
  console.error('Set WAYPOINT_WEB_PASSWORD (and optionally WAYPOINT_WEB_URL / WAYPOINT_WEB_USER).');
  process.exit(2);
}
const candidates = [
  process.env.WAYPOINT_EDGE,
  'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
  'C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe',
  '/usr/bin/microsoft-edge',
  '/usr/bin/google-chrome',
].filter(Boolean);
const edge = candidates.find(p => existsSync(p));
if (!edge) {
  console.error('Microsoft Edge/Chrome not found. Set WAYPOINT_EDGE.');
  process.exit(2);
}
const port = 9200 + Math.floor(Math.random() * 500);
const profile = mkdtempSync(path.join(tmpdir(), 'wp-e2e-'));
const child = spawn(edge, [
  '--headless=new', `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`,
  '--no-first-run', '--no-default-browser-check', '--disable-gpu', '--window-size=1280,900', 'about:blank',
], { stdio: 'ignore' });
const sleep = ms => new Promise(r => setTimeout(r, ms));
async function waitFor(fn, timeout = 20000, interval = 150) {
  const end = Date.now() + timeout;
  while (Date.now() < end) {
    try { const value = await fn(); if (value) return value; } catch { }
    await sleep(interval);
  }
  throw new Error('timeout');
}
let ws;
let seq = 0;
const pending = new Map();
const errors = [];
function send(method, params = {}) {
  return new Promise((resolve, reject) => {
    const id = ++seq;
    pending.set(id, { resolve, reject });
    ws.send(JSON.stringify({ id, method, params }));
  });
}
async function evalJs(expression) {
  const result = await send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
  if (result.exceptionDetails) throw new Error(result.exceptionDetails.exception?.description || result.exceptionDetails.text);
  return result.result?.value;
}
async function navigate(url) {
  await send('Page.navigate', { url });
  await waitFor(async () => (await evalJs('document.readyState')) === 'complete');
}
const text = () => evalJs('document.body.innerText');
async function clickText(label, selector = 'button, a') {
  const ok = await evalJs(`(() => { const e=[...document.querySelectorAll(${JSON.stringify(selector)})].find(x => (x.textContent||'').includes(${JSON.stringify(label)})); if(!e) return false; e.click(); return true; })()`);
  if (!ok) throw new Error('Not found: ' + label);
}

try {
  const target = await waitFor(async () => (await fetch(`http://127.0.0.1:${port}/json/list`).then(r => r.json())).find(x => x.type === 'page'));
  ws = new WebSocket(target.webSocketDebuggerUrl);
  await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
  ws.onmessage = event => {
    const message = JSON.parse(event.data);
    if (message.id && pending.has(message.id)) {
      const item = pending.get(message.id);
      pending.delete(message.id);
      if (message.error) item.reject(new Error(message.error.message)); else item.resolve(message.result);
    } else if (message.method === 'Runtime.exceptionThrown') {
      errors.push(message.params.exceptionDetails.exception?.description || message.params.exceptionDetails.text);
    }
  };
  await send('Page.enable');
  await send('Runtime.enable');

  await navigate(`${base}/Login`);
  await evalJs(`document.querySelector('#username').value=${JSON.stringify(user)}; document.querySelector('#password').value=${JSON.stringify(password)}; document.querySelector('form').submit(); true`);
  await waitFor(async () => (await text()).includes('Server overview') && !(await text()).includes('Incorrect user'));
  console.log('login: OK');
  await sleep(2200);
  let refreshed = false;
  for (let i = 0; i < 20 && !refreshed; i++) {
    try { await clickText('Refresh'); } catch { }
    await sleep(400);
    refreshed = (await text()).includes('Checkout refreshed.');
  }
  console.log('blazor refresh:', refreshed ? 'OK' : 'FAILED');
  if (!refreshed) throw new Error('Blazor circuit did not respond to Refresh.');

  for (const page of ['install', 'connect', 'logs', 'mods', 'modules', 'leagues', 'backups', 'accounts']) {
    await navigate(`${base}/${page}`);
    await sleep(1500);
    const loaded = await evalJs(`document.querySelector('main.content')?.innerText.length > 0`);
    console.log(`/${page}:`, loaded ? 'OK' : 'EMPTY');
    if (!loaded) throw new Error(`/${page} did not render.`);
  }

  await navigate(`${base}/Logout`);
  await waitFor(async () => await evalJs(`!!document.querySelector('form button')`));
  await evalJs(`document.querySelector('form').submit(); true`);
  await waitFor(async () => await evalJs(`!!document.querySelector('#username')`));
  console.log('logout: OK');
  console.log('browser exceptions:', errors.length ? errors : 'none');
  if (errors.length) process.exitCode = 1;
  await send('Browser.close').catch(() => { });
} catch (error) {
  console.error('E2E ERROR:', error.stack || error.message);
  try { console.error((await text()).slice(0, 1500)); } catch { }
  process.exitCode = 1;
} finally {
  try { ws?.close(); } catch { }
  try { child.kill(); } catch { }
  await sleep(400);
  try { rmSync(profile, { recursive: true, force: true }); } catch { }
  process.exit(process.exitCode ?? 0);
}
