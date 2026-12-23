import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { mkdir, mkdtemp, readFile, writeFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { setTimeout as pause } from 'node:timers/promises';

const [serverExe, mediaExe, ffmpegExe, playwright] = process.argv.slice(2).map(x => resolve(x));
if (!playwright) throw new Error('Usage: node tests/smoke.mjs <server.exe> <mediamtx.exe> <ffmpeg.exe> <playwright-core directory>');
const withDesktop = process.argv.includes('--desktop');
const withHardware = process.argv.includes('--hardware');
const lastId = process.argv.includes('--pc100') ? 'pc100' : 'pc02';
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
  const encoder = withHardware
    ? ['-c:v', 'h264_qsv', '-preset', 'veryfast', '-async_depth', '1', '-look_ahead', '0',
      '-profile:v', 'baseline', '-pix_fmt', 'nv12', '-b:v', '600k', '-maxrate', '600k', '-bufsize', '120k']
    : ['-c:v', 'libx264', '-threads', '2', '-pix_fmt', 'yuv420p', '-profile:v', 'baseline',
      '-preset', 'ultrafast', '-tune', 'zerolatency'];
  return start(ffmpegExe, [
    '-hide_banner', '-loglevel', 'error', ...input,
    '-an', ...encoder, '-bf', '0', '-r', String(rate), '-g', String(rate),
    '-f', 'whip', '-tls_verify', '1', '-authorization', ticket.token, origin + '/media/' + ticket.path + '/whip'
  ], {}, ticket.path);
}

try {
  const init = start(serverExe, ['--initialize', lab, origin, String(Number(lastId.slice(2)))]);
  const initExit = await new Promise((done, fail) => { init.once('exit', done); init.once('error', fail); });
  assert.equal(initExit, 0);
  for (const name of ['server.json', 'credentials.json']) {
    const file = resolve(lab, name);
    const config = JSON.parse(await readFile(file, 'utf8'));
    config.studentIds[0] = '00123';
    await writeFile(file, JSON.stringify(config), 'utf8');
  }
  const configured = JSON.parse(await readFile(resolve(lab, 'server.json'), 'utf8'));
  const pairings = Object.fromEntries(configured.devices.filter(d => d.id === 'pc01' || d.id === lastId).map(device => [device.id,
    { id: randomUUID(), keyHash: device.keyHash, pairedAt: new Date().toISOString() }]));
  await writeFile(resolve(lab, 'activity.pairings.json'), JSON.stringify(pairings));
  start(serverExe, [], { CLASSROOM_CONFIG: resolve(lab, 'server.json'), STUDENT_LOOKUP_API_KEY: '' }, 'ASP.NET');
  start(mediaExe, [resolve('config/mediamtx.yaml')],
    { MTX_LOGLEVEL: 'debug', MTX_API: 'yes', MTX_APIADDRESS: '127.0.0.1:19197', MTX_AUTHHTTPEXCLUDE_0_ACTION: 'api' }, 'MediaMTX');
  await waitFor(async () => {
    try { return (await fetch(origin + '/health')).ok; }
    catch { return false; }
  }, 'ASP.NET did not come online');

  const configs = await Promise.all(['credentials.json', 'pc01.json', lastId + '.json']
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
  assert.equal((await pulse(devices[0], first.id)).sessionRejected, true, 'a logged-out session cannot resume');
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
  let broadcastAudience = null;
  let broadcastStills = [];
  const plan = (control = true, broadcastFullScreen = false) => api('/api/teacher/plan', {
    token: owner, body: { desks: ['pc01', lastId], focus: 'pc01', control, broadcast: true,
      nativeResolution: true, broadcastFullScreen, broadcastTargets: broadcastAudience, broadcastStills }, status: 204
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
  const targetedPlan = (targets, snapshot = null, stills = []) => api('/api/teacher/plan', {
    token: owner, body: { desks: [], control: false, broadcast: targets !== false,
      broadcastTargets: targets || null, broadcastSnapshot: snapshot, broadcastStills: stills,
      locks: [{ device: d1.deviceId, locks: 1 }] }, status: 204
  });
  const receiverPulse = token => api('/api/station/pulse', {
    token, body: { sessionId: token === devices[0] ? second.id : null, video: false, presentationModes: true, lockControls: true }
  });
  const snapshot = async () => {
    const id = randomUUID();
    const bytes = Buffer.from([0xff, 0xd8, 0xff, 0xd9]);
    const response = await fetch(origin + '/api/teacher/broadcast-snapshot/' + id, {
      method: 'POST', headers: { Authorization: 'Bearer ' + owner, 'Content-Type': 'image/jpeg' }, body: bytes
    });
    assert.equal(response.status, 204);
    return { id, bytes };
  };
  const fetchImage = (token, id) => fetch(origin + '/api/station/broadcast-snapshot/' + id,
    { headers: { Authorization: 'Bearer ' + token } });
  await targetedPlan([d1.deviceId]);
  const firstReceiver = await receiverPulse(devices[0]);
  assert.equal(firstReceiver.broadcast, true);
  assert.equal(firstReceiver.locks, 1);
  assert.equal((await receiverPulse(devices[1])).broadcast, false);
  const broadcastRead = { path: 'teacher', action: 'read' };
  const affectedTicket = await api('/api/media/ticket', { token: devices[0], body: broadcastRead });
  await api('/api/media/ticket', { token: devices[1], body: broadcastRead, status: 403 });
  const frozen = await snapshot();
  assert.equal((await fetchImage(devices[0], frozen.id)).status, 404, 'a staged image is private until activated');
  await targetedPlan([d1.deviceId], frozen.id);
  assert.equal((await receiverPulse(devices[0])).broadcastSnapshot, frozen.id);
  assert.equal((await fetchImage(devices[1], frozen.id)).status, 404);
  const response = await fetchImage(devices[0], frozen.id);
  assert.equal(response.status, 200);
  assert.deepEqual(Buffer.from(await response.arrayBuffer()), frozen.bytes);
  const replacement = await snapshot();
  await targetedPlan(null, replacement.id);
  assert.equal((await receiverPulse(devices[1])).broadcastSnapshot, replacement.id);
  assert.equal((await fetchImage(devices[0], frozen.id)).status, 404);
  await targetedPlan([d2.deviceId], replacement.id);
  const removedReceiver = await receiverPulse(devices[0]);
  assert.equal(removedReceiver.broadcast, false);
  assert.equal(removedReceiver.locks, 1, 'stopping a share preserves the requested screen lock');
  assert.equal((await fetchImage(devices[0], replacement.id)).status, 404);
  assert.equal((await fetch(origin + '/api/media/fallback/teacher', {
    headers: { Authorization: 'Bearer ' + affectedTicket.token }
  })).status, 403);
  assert.equal((await receiverPulse(devices[1])).broadcast, true);
  await targetedPlan([d2.deviceId]);
  assert.ok(!(await receiverPulse(devices[1])).broadcastSnapshot);
  assert.equal((await fetchImage(devices[1], replacement.id)).status, 404);
  await targetedPlan(false);
  assert.equal((await receiverPulse(devices[1])).broadcast, false);
  console.log('PASS targeted sharing, restricted snapshot access, freeze, replace, resume, partial stop and retained locks');
  await targetedPlan(null);
  const pc01Image = await snapshot();
  const pc02Image = await snapshot();
  const firstStill = { device: d1.deviceId, snapshot: pc01Image.id };
  const secondStill = { device: d2.deviceId, snapshot: pc02Image.id };
  await targetedPlan(null, null, [firstStill]);
  assert.equal((await receiverPulse(devices[0])).broadcastSnapshot, pc01Image.id);
  assert.ok(!(await receiverPulse(devices[1])).broadcastSnapshot);
  await targetedPlan(null, null, [firstStill, secondStill]);
  assert.equal((await receiverPulse(devices[1])).broadcastSnapshot, pc02Image.id);
  assert.equal((await fetchImage(devices[0], pc02Image.id)).status, 404);
  assert.equal((await fetchImage(devices[1], pc01Image.id)).status, 404);
  const refreshedImage = await snapshot();
  await targetedPlan(null, null, [{ ...firstStill, snapshot: refreshedImage.id }, secondStill]);
  assert.equal((await receiverPulse(devices[0])).broadcastSnapshot, refreshedImage.id);
  assert.equal((await receiverPulse(devices[1])).broadcastSnapshot, pc02Image.id);
  assert.equal((await fetchImage(devices[0], pc01Image.id)).status, 404);
  await targetedPlan([d2.deviceId], null, [secondStill]);
  assert.equal((await receiverPulse(devices[0])).broadcast, false);
  assert.equal((await receiverPulse(devices[0])).locks, 1);
  assert.equal((await receiverPulse(devices[1])).broadcastSnapshot, pc02Image.id);
  await targetedPlan(false);
  console.log('PASS independent freeze, replacement and partial stop preserve other stations and screen locks');
  await plan(false);
  assert.equal((await pulse(devices[0], second.id)).capture, 'focus');
  const nativeView = await pulse(devices[0], second.id, true);
  assert.equal(nativeView.capture, 'focus-native');
  assert.equal(nativeView.control, false);
  assert.equal((await pulse(devices[1], null, true)).capture, 'preview');
  await input('pc01', wheel, 403);
  const pasteText = { kind: 'paste', clipboardText: 'ทดสอบวางคลิปบอร์ด' };
  const sendCopiedFile = (token, desk, body = Buffer.from('sample')) =>
    fetch(origin + '/api/teacher/input-files?device=' + desk + '&name=copy-test.txt', {
      method: 'POST', headers: { Authorization: 'Bearer ' + token, 'Content-Type': 'application/octet-stream' }, body
  });
  await input('pc01', pasteText, 403);
  assert.equal((await sendCopiedFile(owner, 'pc01')).status, 403);
  await plan();
  assert.equal((await pulse(devices[0], second.id, true)).control, true);
  await input(lastId, wheel, 403);
  await input('pc01', wheel, 204);
  await input('pc01', drag, 204);
  await input('pc01', { ...drag, endX: 1.1 }, 400);
  await input('pc01', pasteText, 400);
  await api('/api/station/pulse', { token: devices[0], body: {
    sessionId: second.id, video: true, extendedViewer: true, clipboardTools: true, largeFileTransfers: true, management: true
  } });
  await input(lastId, pasteText, 403);
  await input('pc01', { ...pasteText, clipboardText: 'a'.repeat(8193) }, 400);
  await input('pc01', pasteText, 204);
  assert.equal((await sendCopiedFile(devices[0], 'pc01')).status, 403);
  assert.equal((await sendCopiedFile(owner, lastId)).status, 403);
  const clipboardFile = Buffer.alloc(32 * 1024 * 1024, 'clipboard file fixture');
  assert.equal((await sendCopiedFile(owner, 'pc01', clipboardFile)).status, 200);
  const [clipboardTask] = (await api('/api/station/tools', { token: devices[0] })).tasks;
  assert.equal(clipboardTask.value, clipboardFile.length);
  const clipboardDownload = await fetch(origin + '/api/station/tools/files/' + clipboardTask.id, {
    headers: { Authorization: 'Bearer ' + devices[0] }
  });
  assert.equal(clipboardDownload.status, 200);
  const clipboardDigest = createHash('sha256');
  for await (const part of clipboardDownload.body) clipboardDigest.update(part);
  assert.equal(clipboardDigest.digest('hex'), createHash('sha256').update(clipboardFile).digest('hex'));
  await api('/api/station/tools/report', { token: devices[0], status: 204,
    body: { id: clipboardTask.id, success: true, message: 'copied file verified' } });
  console.log('PASS clipboard text and 32 MiB file transfer are restricted to the actively controlled station');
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
    await ticket(devices[0], 'desk-' + lastId, 'read', 403);
    await ticket(devices[0], 'teacher', 'publish', 403);
    const bad = await fetch(origin + '/media/teacher/whip', {
      method: 'POST', headers: { 'Content-Type': 'application/sdp' }, body: 'v=0\r\n'
    });
    assert.equal(bad.status, 401);
    const published = await Promise.all([
      ticket(owner, 'teacher', 'publish'),
      ticket(devices[0], 'desk-pc01', 'publish'),
      ticket(devices[1], 'desk-' + lastId, 'publish')
    ]);
    // Optional: build tests/BroadcastSmoke and set SLC_TEST_CHROME to Chrome for Testing.
    const chrome = process.env.SLC_TEST_CHROME;
    const teacherPublisher = chrome
      ? spawn(resolve('tests/BroadcastSmoke/bin/Debug/net10.0-windows/BroadcastSmoke.exe'),
        ['--chrome-source', ffmpegExe, chrome, lab], { windowsHide: true })
      : publish(published[0], 'testsrc2', 15);
    let chromeReady = false;
    if (chrome) {
      children.push({ child: teacherPublisher, label: 'Chrome test source', errors: '' });
      teacherPublisher.stderr.on('data', chunk => console.error(chunk.toString()));
      teacherPublisher.stdout.on('data', chunk => {
        console.log(chunk.toString().trim());
        if (chunk.toString().includes('PASS Chrome')) chromeReady = true;
      });
      teacherPublisher.stdin.end(published[0].token + '\n');
    }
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
      ticket(owner, 'desk-pc01', 'read'), ticket(owner, 'desk-' + lastId, 'read'),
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
    if (chrome) {
      await waitFor(() => chromeReady, 'Chrome JPEG capture failed');
      await Promise.all(viewers.slice(1).map(page => page.waitForFunction(() => {
        const canvas = document.createElement('canvas');
        const ctx = canvas.getContext('2d');
        ctx.drawImage(document.querySelector('video'), 0, 0, 100, 100);
        const [r, , b] = ctx.getImageData(50, 50, 1, 1).data;
        window.seenBlue ||= b > 160 && r < 100;
        window.seenRed ||= r > 160 && b < 100;
        return window.seenBlue && window.seenRed;
      }, null, { timeout: 9000 })));
      console.log('PASS Chrome window selection, JPEG and red/blue frames in both WebRTC receivers');
    }
    const broadcastSessions = async state => {
      const response = await fetch('http://127.0.0.1:19197/v3/webrtcsessions/list', { signal: AbortSignal.timeout(2000) });
      assert.equal(response.status, 200, 'MediaMTX test API');
      return ((await response.json()).items ?? []).filter(session => session.path === 'teacher' && session.state === state);
    };
    const broadcastReaders = () => broadcastSessions('read');
    await waitFor(async () => (await broadcastReaders()).length === 2, 'Expected both broadcast receivers');
    const remainingTime = await viewers[2].locator('video').evaluate(video => video.currentTime);
    const selectiveFreeze = await snapshot();
    broadcastStills = [{ device: d1.deviceId, snapshot: selectiveFreeze.id }];
    await plan();
    await waitFor(async () => (await broadcastReaders()).length === 1, 'Frozen station kept its live WebRTC session');
    await viewers[2].waitForFunction(time => document.querySelector('video').currentTime > time + 0.4, remainingTime);
    broadcastAudience = [d2.deviceId];
    broadcastStills = [];
    await plan();
    await waitFor(async () => (await broadcastReaders()).length === 1, 'Removed station kept its WebRTC session');
    await viewers[2].waitForFunction(time => document.querySelector('video').currentTime > time + 0.4, remainingTime);
    console.log('PASS partial stop disconnects the removed WebRTC receiver and leaves the other stream running');
    await Promise.all(viewers.slice(1).map(page => page.close()));
    const presentation = await browser.newPage();
    await presentation.goto(origin + '/player.html?presentation=1');
    assert.equal(await presentation.locator('#empty').isVisible(), false);
    await presentation.evaluate(() => {
      window.frameReports = 0;
      window.chrome ??= {};
      window.chrome.webview = { postMessage(message) {
        if (message.kind === 'frame' && message.id === 'teacher' && message.state === 'live') window.frameReports++;
      } };
      const draw = CanvasRenderingContext2D.prototype.drawImage;
      CanvasRenderingContext2D.prototype.drawImage = function () {
        CanvasRenderingContext2D.prototype.drawImage = draw;
        throw new DOMException('Simulate a lost frame during startup', 'InvalidStateError');
      };
    });
    await presentation.evaluate(feed => window.classroomFeeds([{
      ...feed, id: 'teacher', label: 'Teacher', focus: true
    }], true), await ticket(devices[1], 'teacher', 'read'));
    await presentation.waitForFunction(() => document.querySelector('#focus .tile')?.dataset.state === 'live' &&
      document.querySelector('#focus canvas')?.width > 0 && window.frameReports >= 2);
    console.log('PASS live presentation survives a failed canvas draw and reports new decoded frames');
    const [currentPublisher] = await broadcastSessions('publish');
    teacherPublisher.kill();
    const retired = await fetch(origin + '/media/teacher/whip/' + currentPublisher.id, {
      method: 'DELETE', headers: { Authorization: 'Bearer ' + published[0].token }
    });
    assert.ok([200, 204, 404].includes(retired.status));
    await presentation.waitForFunction(() => {
      const tile = document.querySelector('#focus .tile');
      return tile.dataset.state === 'cached' && !tile.querySelector('canvas').hidden;
    });
    assert.equal(await presentation.locator('#focus .state').isVisible(), false);
    const cached = await presentation.locator('#focus canvas').evaluate(canvas => canvas.toDataURL());
    await pause(650);
    assert.equal(await presentation.locator('#focus canvas').evaluate(canvas => canvas.toDataURL()), cached);
    await waitFor(async () => (await broadcastSessions('publish')).length === 0, 'Old publisher still open', 30000);
    publish(await ticket(owner, 'teacher', 'publish'), 'testsrc2', 15);
    await waitFor(async () => (await broadcastSessions('publish')).length === 1, 'Restarted publisher is not ready');
    await presentation.evaluate(feed => window.classroomFeeds([{
      ...feed, id: 'teacher', label: 'Teacher', focus: true
    }], true), await ticket(devices[1], 'teacher', 'read'));
    await presentation.waitForFunction(() => document.querySelector('#focus .tile')?.dataset.state === 'live');
    assert.equal(await presentation.locator('#focus canvas').isVisible(), false);
    await presentation.close();
    console.log('PASS a paused teacher publish keeps the last frame and quietly resumes on a fresh frame');
    const expanded = viewers[0];
    const overview = { ...await ticket(owner, 'desk-pc01', 'read'), id: incoming[0].path, label: 'PC01' };
    const overviewTile = expanded.locator('#grid .tile').first();
    await expanded.evaluate(feed => window.classroomFeeds([{ ...feed, paused: true }]), overview);
    await expanded.waitForFunction(() => {
      const tile = document.querySelector('#grid .tile');
      return tile.dataset.state === 'cached' && tile.querySelector('video').srcObject === null &&
        tile.querySelector('.snapshot').width === 320 && !tile.querySelector('.snapshot-label').hidden &&
        tile.querySelector('.live-dot').hidden;
    });
    const savedImage = await overviewTile.locator('.snapshot').evaluate(canvas => canvas.toDataURL());
    await expanded.evaluate(feed => window.classroomFeeds([{ ...feed, token: '' }]), overview);
    assert.equal(await overviewTile.getAttribute('data-state'), 'cached');
    assert.equal(await overviewTile.locator('.snapshot').evaluate(canvas => canvas.toDataURL()), savedImage);
    await expanded.evaluate(feed => window.classroomFeeds([feed]), overview);
    await expanded.waitForFunction(() => document.querySelector('#grid .tile')?.dataset.state === 'live');
    assert.equal(await overviewTile.locator('.snapshot').isVisible(), false);
    await expanded.evaluate(feed => window.classroomFeeds([{ ...feed, paused: true, imagesHidden: true }]), overview);
    assert.equal(await overviewTile.getAttribute('data-state'), 'disabled');
    assert.equal(await overviewTile.locator('.snapshot').isVisible(), false);
    assert.equal(await overviewTile.locator('video').evaluate(video => video.srcObject), null);
    await expanded.evaluate(feed => window.classroomFeeds([{ ...feed, token: '' }]), overview);
    assert.equal(await overviewTile.getAttribute('data-state'), 'cached');
    await expanded.evaluate(feed => window.classroomFeeds([{ ...feed, paused: true, desktopUnavailable: true }]), overview);
    assert.equal(await overviewTile.getAttribute('data-state'), 'protected');
    assert.equal(await overviewTile.locator('.snapshot').evaluate(canvas => canvas.width), 0);
    assert.equal(await overviewTile.locator('video').evaluate(video => video.srcObject), null);
    await expanded.evaluate(feed => window.classroomFeeds([feed]), overview);
    await expanded.waitForFunction(() => document.querySelector('#grid .tile')?.dataset.state === 'live');
    await expanded.evaluate(feed => window.classroomFeeds([{ ...feed, offline: true }]), overview);
    assert.equal(await overviewTile.getAttribute('data-state'), 'offline');
    assert.equal(await overviewTile.locator('.snapshot').evaluate(canvas => canvas.width), 0);
    console.log('PASS overview keeps previews on pause and clears them on protected desktop or when offline');
    const focused = { ...overview, ...await ticket(owner, 'desk-pc01', 'read'), focus: true };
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
    await expanded.evaluate(feed => {
      window.playerMessages = [];
      window.chrome ??= {};
      window.chrome.webview = { postMessage: message => window.playerMessages.push(message) };
      window.classroomFeeds([{ ...feed, control: true, separateCursor: true }], true, false);
    }, focused);
    const firstMove = await expanded.locator('#focus video').evaluate(video => {
      const bounds = video.getBoundingClientRect();
      video.dispatchEvent(new PointerEvent('pointermove', {
        clientX: bounds.left + bounds.width / 2, clientY: bounds.top + bounds.height / 2
      }));
      return window.playerMessages.find(message => message.kind === 'input')?.input;
    });
    assert.equal(firstMove?.kind, 'move', 'Remote hover should send the first move immediately');
    await expanded.locator('#focus video').dispatchEvent('keydown', { code: 'KeyV', key: 'v', ctrlKey: true });
    assert.equal(await expanded.evaluate(() => window.playerMessages.some(message => message.kind === 'paste')), true);
    await expanded.waitForFunction(() => window.playerMessages.some(message =>
      message.kind === 'stats' && Number.isFinite(message.bufferMs) && message.bufferMs >= 0));
    console.log('PASS control sends the first pointer move immediately and reports actual video buffer delay');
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
