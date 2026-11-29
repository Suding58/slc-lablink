import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdir, mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { setTimeout as pause } from 'node:timers/promises';

const [serverExe, mediaExe, ffmpegExe, playwright] = process.argv.slice(2).map(x => resolve(x));
if (!playwright) throw new Error('Usage: node tests/smoke.mjs <server.exe> <mediamtx.exe> <ffmpeg.exe> <playwright-core directory>');
const withDesktop = process.argv.includes('--desktop');
const { chromium } = await import(pathToFileURL(resolve(playwright, 'index.mjs')));
await mkdir('test-work', { recursive: true });
const lab = await mkdtemp(resolve('test-work', 'lab-'));
const origin = 'http://127.0.0.1:5078';
const children = [];
let browser;

function start(exe, args, env = {}, label = 'process') {
  const child = spawn(exe, args, {
    env: { ...process.env, ...env }, windowsHide: true, stdio: ['ignore', 'pipe', 'pipe']
  });
  const state = { child, label, errors: '' };
  child.stderr.setEncoding('utf8').on('data', value => { state.errors = (state.errors + value).slice(-1800); });
  child.stdout.setEncoding('utf8').on('data', value => { state.errors = (state.errors + value).slice(-1800); });
  child.on('error', error => { state.errors = error.message; });
  children.push(state);
  return child;
}

async function waitFor(predicate, message, timeout = 18000) {
  const end = Date.now() + timeout;
  while (Date.now() < end) {
    if (await predicate()) return;
    await pause(180);
  }
  throw new Error(message);
}

async function api(path, { token, body, status = 200 } = {}) {
  const response = await fetch(origin + path, {
    method: body === undefined ? 'GET' : 'POST',
    headers: { ...(token ? { Authorization: 'Bearer ' + token } : {}),
      ...(body === undefined ? {} : { 'Content-Type': 'application/json' }) },
    body: body === undefined ? undefined : JSON.stringify(body),
    signal: AbortSignal.timeout(4500)
  });
  assert.equal(response.status, status, path + ': ' + await response.clone().text());
  if (status === 200) return response.json();
}

function publish(ticket, source, rate) {
  const input = source === 'desktop'
    ? ['-filter_complex_threads', '1', '-filter_complex',
      'ddagrab=output_idx=0:framerate=5,hwdownload,format=bgra,scale=320:180:force_divisible_by=2']
    : ['-re', '-f', 'lavfi', '-i', source + '=size=320x180:rate=' + rate];
  return start(ffmpegExe, [
    '-hide_banner', '-loglevel', 'error', ...input,
    '-an', '-c:v', 'libx264', '-threads', '2', '-pix_fmt', 'yuv420p', '-profile:v', 'baseline',
    '-preset', 'ultrafast', '-tune', 'zerolatency', '-bf', '0', '-g', String(rate),
    '-f', 'whip', '-tls_verify', '1', '-authorization', ticket.token, origin + '/media/' + ticket.path + '/whip'
  ], {}, ticket.path);
}

try {
  const init = start(serverExe, ['--initialize', lab, origin, '2']);
  const initExit = await new Promise((done, fail) => { init.once('exit', done); init.once('error', fail); });
  assert.equal(initExit, 0);
  for (const name of ['server.json', 'credentials.json']) {
    const file = resolve(lab, name);
    const config = JSON.parse(await readFile(file, 'utf8'));
    config.studentIds[0] = '00123';
    await writeFile(file, JSON.stringify(config), 'utf8');
  }
  const configured = JSON.parse(await readFile(resolve(lab, 'server.json'), 'utf8'));
  const pairings = Object.fromEntries(configured.devices.map(device => [device.id,
    { id: randomUUID(), keyHash: device.keyHash, pairedAt: new Date().toISOString() }]));
  await writeFile(resolve(lab, 'activity.pairings.json'), JSON.stringify(pairings));
  start(serverExe, [], { CLASSROOM_CONFIG: resolve(lab, 'server.json'), STUDENT_LOOKUP_API_KEY: '' }, 'ASP.NET');
  start(mediaExe, [resolve('config/mediamtx.yaml')], { MTX_LOGLEVEL: 'debug' }, 'MediaMTX');
  await waitFor(async () => {
    try { return (await fetch(origin + '/health')).ok; }
    catch { return false; }
  }, 'ASP.NET did not come online');

  const configs = await Promise.all(['credentials.json', 'pc01.json', 'pc02.json']
    .map(async path => JSON.parse(await readFile(resolve(lab, path), 'utf-8'))));
  const [credentials, d1, d2] = configs;
  const devices = [d1, d2].map(d => d.deviceId + '.' + d.deviceKey);
  await api('/api/teacher/desks', { status: 401 });
  await api('/api/teacher/desks', { token: devices[0], status: 403 });
  const owner = (await api('/api/teacher/login', { body: credentials.teacher })).token;
  await api('/api/station/connection', { status: 401 });
  assert.equal((await api('/api/station/connection', { token: devices[0] })).deviceId, d1.deviceId);
  const pairedDesks = await api('/api/teacher/desks', { token: owner });
  assert.equal(pairedDesks.length, 2);
  assert.ok(pairedDesks.every(desk => desk.pairingId && !desk.online),
    'testing a provisioned profile should not register a live station');
  const pulse = (token, sessionId = null, extendedViewer = false, presentationModes = false) =>
    api('/api/station/pulse', { token, body: { sessionId, video: false, extendedViewer, presentationModes } });
  await pulse(devices[0]);
  assert.deepEqual((await api('/api/teacher/desks', { token: owner })).filter(desk => desk.online).map(desk => desk.id), [d1.deviceId]);
  await pulse(devices[1]);
  assert.equal((await api('/api/teacher/desks', { token: owner })).filter(d => d.online).length, 2);

  await api('/api/station/login', { token: devices[0], body: { studentId: 'student01' }, status: 400 });
  await api('/api/station/login', { token: devices[0], body: { studentId: '90000' }, status: 404 });
  const login = index => api('/api/station/login', {
    token: devices[0], body: { studentId: credentials.studentIds[index] }
  });
  const first = await login(0);
  assert.equal(first.user, credentials.studentIds[0]);
  await pulse(devices[0], first.id);
  assert.equal((await api('/api/teacher/desks', { token: owner }))[0].student, first.user);
  const entry = (type, value, sessionId) => ({ id: randomUUID().replaceAll('-', ''),
    occurred: new Date().toISOString(), type, value, sessionId });
  const old = entry('web', 'example.org', first.id);
  const logout = entry('logout', null, first.id);
  const anonymous = entry('app', 'notepad', null);
  await pulse(devices[0]);
  assert.equal((await api('/api/teacher/desks', { token: owner }))[0].student, null);
  const second = await login(1);
  await pulse(devices[0], second.id);
  const latest = entry('app', 'calc', second.id);
  const log = (token, body, status = 204) => api('/api/station/log', { token, body, status });
  await log(devices[1], [old], 400);
  const pending = [old, logout, anonymous, latest];
  await log(devices[0], pending);
  await log(devices[0], pending);
  const history = await api('/api/teacher/history?device=pc01', { token: owner });
  assert.equal(history.length, 6);
  assert.equal(history.find(row => row.id === old.id).student, first.user);
  assert.equal(Date.parse(history.find(row => row.id === old.id).occurred), Date.parse(old.occurred));
  assert.equal(history.find(row => row.id === anonymous.id).student, null);
  assert.equal(history.find(row => row.id === latest.id).student, second.user);
  console.log('PASS login, logout, anonymous activity, delayed batch and replay deduplication');

  await api('/api/teacher/input/pc01', { token: owner, body: { kind: 'key', key: 65 }, status: 403 });
  const plan = (control = true, broadcastFullScreen = false) => api('/api/teacher/plan', {
    token: owner, body: { desks: ['pc01', 'pc02'], focus: 'pc01', control, broadcast: true,
      nativeResolution: true, broadcastFullScreen }, status: 204
  });
  const input = (device, body, status) => api('/api/teacher/input/' + device, { token: owner, body, status });
  const wheel = { kind: 'wheel', x: 0.4, y: 0.5, wheel: -1 };
  const drag = { kind: 'drag', x: 0.2, y: 0.1, endX: 0.6, endY: 0.9 };
  await plan(false);
  const windowed = await pulse(devices[0], second.id, true, true);
  assert.equal(windowed.broadcast, true);
  assert.equal(windowed.broadcastFullScreen, false);
  await plan(false, true);
  assert.equal((await pulse(devices[0], second.id, true, true)).broadcastFullScreen, true);
  const legacy = await pulse(devices[1], null, true);
  assert.equal(legacy.broadcast, true);
  assert.equal(legacy.broadcastFullScreen, false);
  await api('/api/teacher/plan', {
    token: owner, body: { desks: [], control: false, broadcast: false, broadcastFullScreen: true }, status: 409
  });
  await api('/api/teacher/plan', {
    token: owner, body: { desks: [], control: false, broadcast: false }, status: 204
  });
  const stopped = await pulse(devices[0], second.id, true, true);
  assert.equal(stopped.broadcast, false);
  assert.equal(stopped.broadcastFullScreen, false);
  console.log('PASS windowed and fullscreen broadcast plans, legacy students and stop');
  await plan(false);
  assert.equal((await pulse(devices[0], second.id)).capture, 'focus');
  const nativeView = await pulse(devices[0], second.id, true);
  assert.equal(nativeView.capture, 'focus-native');
  assert.equal(nativeView.control, false);
  assert.equal((await pulse(devices[1], null, true)).capture, 'preview');
  await input('pc01', wheel, 403);
  await plan();
  assert.equal((await pulse(devices[0], second.id, true)).control, true);
  await input('pc02', wheel, 403);
  await input('pc01', wheel, 204);
  await input('pc01', drag, 204);
  await input('pc01', { ...drag, endX: 1.1 }, 400);
  await pause(4250);
  assert.equal((await api('/api/teacher/desks', { token: owner })).find(desk => desk.id === 'pc01').online, true);
  await input('pc01', wheel, 403);
  await pulse(devices[0], second.id, true);
  await input('pc01', wheel, 204);
  await pulse(devices[0], second.id);
  await input('pc01', drag, 400);
  await plan(false);
  await input('pc01', { kind: 'key', key: 65 }, 403);
  await plan();
  console.log('PASS view-only, exclusive control, input validation and native capture negotiation');
  await api('/api/station/chat', { token: devices[0], body: { message: 'ขอความช่วยเหลือ' }, status: 204 });
  const chat = await api('/api/teacher/chat', { token: owner });
  assert.deepEqual(chat.map(item => [item.device, item.student, item.message]),
    [['pc01', second.user, 'ขอความช่วยเหลือ']]);
  const refresh = setInterval(() => { void plan().catch(() => {}); }, 2200);
  const ticket = (token, path, action, status = 200) =>
    api('/api/media/ticket', { token, body: { path, action }, status });
  try {
    await ticket(devices[0], 'desk-pc02', 'read', 403);
    await ticket(devices[0], 'teacher', 'publish', 403);
    const bad = await fetch(origin + '/media/teacher/whip', {
      method: 'POST', headers: { 'Content-Type': 'application/sdp' }, body: 'v=0\r\n'
    });
    assert.equal(bad.status, 401);
    const published = await Promise.all([
      ticket(owner, 'teacher', 'publish'),
      ticket(devices[0], 'desk-pc01', 'publish'),
      ticket(devices[1], 'desk-pc02', 'publish')
    ]);
    publish(published[0], 'testsrc2', 15);
    publish(published[1], withDesktop ? 'desktop' : 'smptebars', 5);
    publish(published[2], 'testsrc2', 5);
    browser = await chromium.launch({ channel: 'msedge', headless: true });
    const viewers = await Promise.all([browser.newPage(), browser.newPage(), browser.newPage()]);
    for (const page of viewers) {
      page.on('response', response => {
        if (response.url().includes('/whep') && response.request().method() === 'POST')
          console.log('WHEP response', response.status(), response.headers().location?.replace(/\/[^/]+$/, '/[session]'));
      });
      page.on('pageerror', error => console.error(error.message));
    }
    const incoming = await Promise.all([
      ticket(owner, 'desk-pc01', 'read'), ticket(owner, 'desk-pc02', 'read'),
      ticket(devices[0], 'teacher', 'read'), ticket(devices[1], 'teacher', 'read')
    ]);
    await Promise.all(viewers.map(page => page.goto(origin + '/player.html')));
    const rows = [
      incoming.slice(0, 2), incoming.slice(2, 3), incoming.slice(3, 4)
    ];
    for (const [i, page] of viewers.entries())
      await page.evaluate(tickets => window.classroomFeeds(tickets.map(feed =>
        ({ ...feed, id: feed.path, label: feed.path }))), rows[i]);
    await Promise.all(viewers.map((page, i) => page.waitForFunction(count => {
      const videos = [...document.querySelectorAll('video')];
      return videos.length === count && videos.every(v => v.videoWidth > 0 && v.currentTime > 0.4);
    }, rows[i].length, { timeout: 16000 }))).catch(async error => {
      for (const page of viewers) console.error(await page.locator('.tile').evaluateAll(tiles =>
        tiles.map(tile => ({ error: tile.dataset.error, time: tile.querySelector('video').currentTime }))));
      throw error;
    });
    console.log('PASS WebRTC on Windows loopback: one teacher to two readers, two desks to one teacher concurrently');
    const expanded = viewers[0];
    const focused = { ...incoming[0], id: incoming[0].path, label: 'PC01', focus: true };
    await expanded.setViewportSize({ width: 240, height: 140 });
    await expanded.evaluate(feed => window.classroomFeeds([feed], true, false), focused);
    await expanded.waitForFunction(() => {
      const video = document.querySelector('#focus video');
      return video?.videoWidth === 320 && video.getBoundingClientRect().width === 240 &&
        video.getBoundingClientRect().height === 140;
    });
    await expanded.evaluate(feed => window.classroomFeeds([feed], true, true), focused);
    await expanded.waitForFunction(() => {
      const video = document.querySelector('#focus video');
      return video?.getBoundingClientRect().width === 320 && video.parentElement.scrollWidth > 240 &&
        video.parentElement.scrollHeight > 140;
    });
    console.log('PASS expanded viewer fits the window and scrolls a larger stream at actual pixels');
    if (withDesktop) console.log('PASS physical Windows desktop capture decoded by the teacher player on loopback');
  } finally { clearInterval(refresh); }
} catch (error) {
  for (const state of children)
    if (state.errors) console.error(state.label + ': ' + state.errors.replaceAll(/[a-f0-9]{48}/g, '[credential]'));
  throw error;
} finally {
  if (browser) await browser.close();
  for (const { child } of children.reverse()) if (child.exitCode === null) child.kill();
}
