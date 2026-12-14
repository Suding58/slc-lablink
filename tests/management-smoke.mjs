import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:net';
import { request } from 'node:http';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { setTimeout as pause } from 'node:timers/promises';
import { createHash, randomUUID } from 'node:crypto';

const executable = resolve(process.argv[2] ?? 'src/Server/bin/Debug/net10.0/Classroom.Server.exe');
const lab = await mkdtemp(join(tmpdir(), 'classroom-management-'));
const portProbe = createServer();
await new Promise(done => portProbe.listen(0, '127.0.0.1', done));
const origin = 'http://127.0.0.1:' + portProbe.address().port;
await new Promise(done => portProbe.close(done));
let server;

function run(args, options = {}) {
  return spawn(executable, args, { windowsHide: true, stdio: 'ignore', ...options });
}

function waitExit(process) {
  return new Promise((done, fail) => {
    process.once('exit', done);
    process.once('error', fail);
  });
}

async function start() {
  server = run([], { env: { ...process.env, CLASSROOM_CONFIG: join(lab, 'server.json'), STUDENT_LOOKUP_API_KEY: '' } });
  for (let i = 0; i < 75; i++) {
    try { if ((await fetch(origin + '/health')).ok) return; }
    catch {}
    if (server.exitCode !== null) throw new Error('Test server exited. Check whether local port 5079 is already in use.');
    await pause(100);
  }
  throw new Error('Test server never started.');
}

async function stop() {
  if (server?.exitCode === null) {
    const finished = waitExit(server);
    server.kill();
    await finished;
  }
}

async function call(path, { token, body, code = 200, raw, post = false } = {}) {
  const headers = token ? { Authorization: 'Bearer ' + token } : {};
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const response = await fetch(origin + path, {
    method: post || body !== undefined || raw !== undefined ? 'POST' : 'GET',
    headers, body: raw ?? (body === undefined ? undefined : JSON.stringify(body)), signal: AbortSignal.timeout(5000)
  });
  assert.equal(response.status, code, path + ' ' + await response.clone().text());
  return response;
}

try {
  assert.equal(await waitExit(run(['--initialize', lab, origin, '3'])), 0);
  const config = async name => JSON.parse(await readFile(join(lab, name + '.json'), 'utf8'));
  const credentials = (await config('credentials')).teacher;
  const tokens = await Promise.all(['pc01', 'pc02'].map(async id => {
    const device = await config(id);
    return device.deviceId + '.' + device.deviceKey;
  }));
  const [one, two] = tokens;
  const configuredStations = (await config('server')).devices;
  const pairings = Object.fromEntries(configuredStations.filter(device => ['pc01', 'pc02'].includes(device.id))
    .map(device => [device.id, { id: randomUUID(), keyHash: device.keyHash, pairedAt: new Date().toISOString() }]));
  await writeFile(join(lab, 'activity.pairings.json'), JSON.stringify(pairings));
  await start();
  const login = async () => (await (await call('/api/teacher/login', { body: credentials })).json()).token;
  let teacher = await login();
  const tap = (path, args = {}) => call('/api/teacher/tools/' + path, { token: teacher, ...args });
  const desk = async (token, path = '', args = {}) =>
    await call('/api/station/tools' + path, { token, ...args });
  const ping = async token => await call('/api/station/pulse', {
    token, body: { video: false, management: true, webManagement: true, entry: token === one ? 1 : 0,
      wallpaperTools: token === one, signOutTools: token === one, closeOpenAppsTools: token === one }
  });
  await Promise.all(tokens.map(ping));
  const studentVersion = (display, build) => ({ display, build, remoteUpdate: true });
  const buildPulse = (token, stationName, version) => call('/api/station/pulse', {
    token, body: { video: false, management: true, stationName, version }
  });
  await buildPulse(one, 'PC07', studentVersion('1.0.1', '1.6.71'));
  await buildPulse(two, 'PC06', studentVersion('1.0.2', '1.6.72'));
  const named = await (await call('/api/teacher/desks', { token: teacher })).json();
  assert.deepEqual(named.map(item => [item.id, item.name, item.version.display]),
    [['pc01', 'PC07', '1.0.1'], ['pc02', 'PC06', '1.0.2']]);
  const publication = join(lab, 'updates', 'student');
  const packageBytes = Buffer.from('package manifest fixture');
  await mkdir(publication, { recursive: true });
  await writeFile(join(publication, '1.6.72.zip'), packageBytes);
  await writeFile(join(publication, 'release.json'), JSON.stringify({
    role: 'student', version: '1.6.72', displayVersion: '1.0.2', bytes: packageBytes.length,
    sha256: createHash('sha256').update(packageBytes).digest('hex')
  }));
  const update = { devices: ['pc01', 'pc02'], kind: 13 };
  await tap('update-release', { token: one, code: 403 });
  const published = await (await tap('update-release')).json();
  assert.equal(published.version, '1.6.72');
  assert.equal(published.displayVersion, '1.0.2');
  await tap('action', { token: one, body: update, code: 403 });
  await tap('action', { body: { ...update, text: '1.2.3' }, code: 400 });
  await tap('action', { body: { ...update, expectedUpdateBuild: '1.6.73' }, code: 409 });
  assert.deepEqual((await (await desk(one)).json()).tasks, []);
  await tap('action', { body: { ...update, expectedUpdateBuild: published.version } });
  await tap('action', { body: { devices: ['pc01'], kind: 13 } });
  assert.deepEqual((await (await desk(two)).json()).tasks, []);
  const queuedUpdate = (await (await desk(one)).json()).tasks;
  assert.equal(queuedUpdate.length, 1);
  assert.equal(queuedUpdate[0].kind, 13);
  assert.equal(queuedUpdate[0].text, '1.6.72');
  assert.deepEqual((await (await desk(one)).json()).tasks, []);
  await desk(two, '/report', { body: { id: queuedUpdate[0].id, success: true, message: 'wrong station' }, code: 400 });
  await desk(one, '/report', { body: { id: queuedUpdate[0].id, success: true, message: 'installed v1.0.2' }, code: 204 });
  await buildPulse(one, 'PC07', studentVersion('1.0.2', '1.6.72'));
  const updated = (await (await tap('recent')).json()).filter(item => item.action === 'UpdateProgram');
  assert.ok(updated.some(item => item.device === 'pc02' && item.status === 'done' && item.detail.includes('1.6.72')));
  assert.ok(updated.some(item => item.device === 'pc01' && item.status === 'done' && item.id === queuedUpdate[0].id));
  console.log('PASS LAN release lookup, stale selection rejection, scoped receipts and duplicate prevention');
  await writeFile(join(publication, '1.6.73.zip'), packageBytes);
  await writeFile(join(publication, 'release.json'), JSON.stringify({
    role: 'student', version: '1.6.73', displayVersion: '1.0.2', bytes: packageBytes.length,
    sha256: createHash('sha256').update(packageBytes).digest('hex')
  }));
  const reportUpdate = (token, task, success) => desk(token, '/report',
    { code: 204, body: { id: task.id, success, message: 'update finished' } });
  await tap('action', { body: { ...update, updateMode: 99 }, code: 400 });
  await tap('action', { body: { devices: ['pc01'], kind: 5, value: 30, updateMode: 0 }, code: 400 });
  await tap('action', { body: { ...update, devices: ['pc02', 'pc01'], updateMode: 0 } });
  await tap('action', { body: { devices: ['pc01'], kind: 7, value: 1 } });
  const [unrelated] = (await (await desk(one)).json()).tasks;
  assert.equal(unrelated.kind, 7);
  await reportUpdate(one, unrelated, true);
  assert.deepEqual((await (await desk(one)).json()).tasks, []);
  const [sequentialFirst] = (await (await desk(two)).json()).tasks;
  assert.equal(sequentialFirst.kind, 13);
  assert.deepEqual((await (await desk(one)).json()).tasks, []);
  await reportUpdate(two, sequentialFirst, false);
  const [sequentialSecond] = (await (await desk(one)).json()).tasks;
  assert.equal(sequentialSecond.kind, 13);
  assert.equal(sequentialSecond.text, '1.6.73');
  await reportUpdate(one, sequentialSecond, true);
  await tap('action', { body: { ...update, updateMode: 1 } });
  const parallelTasks = await Promise.all(tokens.map(async token => (await (await desk(token)).json()).tasks));
  assert.deepEqual(parallelTasks.map(tasks => tasks.map(task => task.kind)), [[13], [13]]);
  await Promise.all(tokens.map((token, index) => reportUpdate(token, parallelTasks[index][0], true)));
  console.log('PASS sequential LAN updates wait for results in request order and parallel mode releases both stations');
  const fullRelease = { role: 'student', version: '1.6.73', displayVersion: '1.0.2',
    fullStation: true, bytes: packageBytes.length, sha256: createHash('sha256').update(packageBytes).digest('hex') };
  await writeFile(join(publication, 'release.json'), JSON.stringify(fullRelease));
  await tap('action', { body: { ...update, devices: ['pc01'], updateMode: 0 } });
  assert.deepEqual((await (await desk(one)).json()).tasks, []);
  assert.ok((await (await tap('recent')).json()).some(row => row.device === 'pc01' &&
    row.status === 'failed' && row.detail.includes('Update Service')));
  for (const token of tokens)
    await buildPulse(token, token === one ? 'PC07' : 'PC06',
      { ...studentVersion('1.0.2', '1.6.72'), updateService: true });
  for (const updateMode of [0, 1]) {
    await tap('action', { body: { ...update, devices: ['pc01', 'pc02'], updateMode } });
    const [first] = (await (await desk(one)).json()).tasks;
    assert.equal(first.text, fullRelease.version);
    const second = (await (await desk(two)).json()).tasks;
    assert.equal(second.length, updateMode);
    await reportUpdate(one, first, true);
    const next = second[0] ?? (await (await desk(two)).json()).tasks[0];
    assert.equal(next.text, fullRelease.version);
    await reportUpdate(two, next, true);
  }
  console.log('PASS full station package requires initial service and supports both queue modes');
  await Promise.all(tokens.map(ping));
  await tap('recent', { token: one, code: 403 });
  const noticePath = '/api/teacher/screen-notices';
  const viewNotice = async (token, enabled = true) => (await (await call('/api/station/pulse', {
    token, body: { video: false, management: true, screenNotices: enabled, entry: token === one ? 1 : 0,
      wallpaperTools: token === one, signOutTools: token === one, closeOpenAppsTools: token === one }
  })).json()).notice;
  const submitNotice = async (body, code = 200) => await call(noticePath, { token: teacher, body, code });
  const reportNotice = async (token, id, stage, code = 204) =>
    await call('/api/station/screen-notices/report', { token, body: [{ id, stage }], code });
  const statusOf = async (id, device) => (await (await call(noticePath, { token: teacher })).json())
    .find(batch => batch.notice.id === id)?.targets.find(target => target.device === device);
  await call(noticePath, { token: one, code: 403 });
  await submitNotice({ kind: 99, message: 'invalid', devices: ['pc01'] }, 400);
  await submitNotice({ kind: 0, message: ' ', devices: ['pc01'] }, 400);
  const announcement = (await (await submitNotice({ kind: 0, message: 'ประกาศทดสอบ', devices: ['pc01'] })).json()).notice;
  assert.equal(await viewNotice(one, false), null);
  assert.equal(await viewNotice(two), null);
  assert.equal((await viewNotice(one)).id, announcement.id);
  await reportNotice(two, announcement.id, 1);
  assert.equal((await statusOf(announcement.id, 'pc01')).stage, 0);
  await reportNotice(one, announcement.id, 1);
  assert.equal((await statusOf(announcement.id, 'pc01')).stage, 1);
  await reportNotice(one, announcement.id, 4);
  assert.equal(await viewNotice(one), null);
  assert.equal((await statusOf(announcement.id, 'pc01')).stage, 4);
  const taskMessage = (await (await submitNotice({ kind: 2, message: 'เปิดใบงาน', devices: ['pc01'] })).json()).notice;
  await reportNotice(one, taskMessage.id, 1);
  const urgentBatch = await (await submitNotice({ kind: 3, title: 'ทดสอบเร่งด่วน', message: 'หยุดใช้งานชั่วคราว', all: true })).json();
  const urgent = urgentBatch.notice;
  assert.deepEqual(urgentBatch.targets.map(row => row.device), ['pc01', 'pc02']);
  assert.equal((await viewNotice(one)).id, urgent.id);
  assert.equal((await viewNotice(two)).id, urgent.id);
  await reportNotice(one, urgent.id, 1);
  await reportNotice(one, urgent.id, 3);
  assert.equal((await statusOf(urgent.id, 'pc01')).stage, 1);
  await reportNotice(one, urgent.id, 2);
  const acknowledgedNotice = await statusOf(urgent.id, 'pc01');
  assert.equal(acknowledgedNotice.stage, 2);
  assert.ok(acknowledgedNotice.displayedAt);
  assert.equal((await viewNotice(one)).id, taskMessage.id);
  await reportNotice(one, taskMessage.id, 2);
  await reportNotice(two, urgent.id, 1);
  await tap('action', { body: { devices: ['pc01', 'pc03'], kind: 5, value: 35 } });
  let batchRows = (await (await tap('recent')).json()).filter(row => row.action === 'SetVolume');
  assert.equal(batchRows.length, 2);
  assert.equal(batchRows[0].batch, batchRows[1].batch);
  assert.equal(batchRows.find(row => row.device === 'pc03').status, 'offline');
  assert.equal(batchRows.find(row => row.device === 'pc01').status, 'queued');
  const [{ id: resultJob }] = (await (await desk(one)).json()).tasks;
  batchRows = await (await tap('recent')).json();
  assert.equal(batchRows.find(row => row.id === resultJob).status, 'sent');
  await desk(one, '/report', { code: 204, body: { id: resultJob, success: true, message: 'volume changed' } });
  await tap('action', { body: { devices: ['pc03'], kind: 5, value: 65 } });
  batchRows = await (await tap('recent')).json();
  const completed = batchRows.find(row => row.id === resultJob);
  assert.equal(completed.status, 'done');
  assert.notEqual(completed.batch, batchRows[0].batch);
  await desk(teacher, '', { code: 403 });
  await call('/api/station/guest-access', { token: teacher, body: credentials, code: 403 });
  await call('/api/station/guest-access', { token: one, body: { ...credentials, password: 'wrong-fixture-password' }, code: 401 });
  await call('/api/station/guest-access', { token: one, body: credentials, code: 204 });
  await tap('action', { token: one, body: { devices: ['pc01'], kind: 9 }, code: 403 });
  await tap('action', { body: { devices: ['pc01', 'pc02'], kind: 9 } });
  assert.equal((await (await desk(one)).json()).tasks[0].kind, 9);
  assert.deepEqual((await (await desk(two)).json()).tasks, []);
  await call('/api/station/pulse', { token: one, body: {
    video: false, management: true, entry: 3, signOutTools: true, closeOpenAppsTools: true
  } });
  const guest = (await (await call('/api/teacher/desks', { token: teacher })).json()).find(desk => desk.id === 'pc01');
  assert.equal(guest.entry, 3);
  assert.equal(guest.student, null);
  await tap('action', { token: one, body: { devices: ['pc01'], kind: 11 }, code: 403 });
  await tap('action', { body: { devices: ['pc01'], kind: 11, value: 5 }, code: 400 });
  await tap('action', { body: { devices: ['pc01', 'pc02'], kind: 11 } });
  const [signOut] = (await (await desk(one)).json()).tasks;
  assert.equal(signOut.kind, 11);
  assert.deepEqual((await (await desk(two)).json()).tasks, []);
  await desk(one, '/report', { code: 204, body: { id: signOut.id, success: true, message: 'signed out' } });
  assert.ok((await (await tap('recent')).json()).some(item => item.action === 'SignOut' && item.device === 'pc02' && item.status === 'failed'));
  await tap('action', { token: one, body: { devices: ['pc01'], kind: 12 }, code: 403 });
  await tap('action', { body: { devices: ['pc01'], kind: 12, text: 'chrome' }, code: 400 });
  await tap('action', { body: { devices: ['pc01', 'pc02'], kind: 12 } });
  const closeApps = (await (await desk(one)).json()).tasks.find(task => task.kind === 12);
  assert.ok(closeApps, 'Compatible station receives the close-open-apps command');
  assert.ok(!(await (await desk(two)).json()).tasks.some(task => task.kind === 12), 'An older station receives no new command');
  await desk(one, '/report', { code: 204, body: { id: closeApps.id, success: true, message: 'close requests sent' } });
  const closeResults = (await (await tap('recent')).json()).filter(item => item.action === 'CloseOpenApps');
  assert.ok(closeResults.some(item => item.device === 'pc01' && item.status === 'done'));
  assert.ok(closeResults.some(item => item.device === 'pc02' && item.status === 'failed'));
  const desktopPulse = (unavailable = false) => call('/api/station/pulse', {
    token: one, body: { video: true, management: true, desktopActions: true, desktopUnavailable: unavailable }
  });
  await desktopPulse();
  for (const kind of [14, 15]) {
    await tap('action', { token: one, body: { devices: ['pc01'], kind }, code: 403 });
    await tap('action', { body: { devices: ['pc01'], kind, text: 'not allowed' }, code: 400 });
    await tap('action', { body: { devices: ['pc01', 'pc02'], kind } });
    const [desktopCommand] = (await (await desk(one)).json()).tasks;
    assert.equal(desktopCommand.kind, kind);
    assert.deepEqual((await (await desk(two)).json()).tasks, []);
    await desk(one, '/report', { code: 204, body: { id: desktopCommand.id, success: true, message: 'received' } });
  }
  const plan = body => call('/api/teacher/plan', { token: teacher, body, code: 204 });
  const input = code => call('/api/teacher/input/pc01', { token: teacher, body: { kind: 'key', key: 65 }, code });
  await plan({ desks: ['pc01'], focus: 'pc01', control: true, broadcast: false });
  await input(204);
  await desktopPulse(true);
  const secureDesk = (await (await call('/api/teacher/desks', { token: teacher })).json()).find(item => item.id === 'pc01');
  assert.equal(secureDesk.desktopUnavailable, true);
  assert.equal(secureDesk.video, false);
  await input(403);
  await tap('action', { body: { devices: ['pc01'], kind: 15 } });
  assert.deepEqual((await (await desk(one)).json()).tasks, []);
  await plan({ desks: [], control: false, broadcast: false });
  console.log('PASS desktop actions are scoped and video, remote input and Show Desktop pause during protected desktop');

  const sessionInstance = randomUUID();
  const sessionPulse = (instance, unavailable = false, code = 200) => call('/api/station/pulse', {
    token: one, body: { video: false, management: true, desktopUnavailable: unavailable, windowsSessionInstance: instance }, code
  });
  await sessionPulse('00000000-0000-0000-0000-000000000000', false, 400);
  await sessionPulse(sessionInstance);
  const sessionDesks = await (await call('/api/teacher/desks', { token: teacher })).json();
  assert.equal(sessionDesks.find(item => item.id === 'pc01').windowsSessionTools, true);
  assert.equal(sessionDesks.find(item => item.id === 'pc02').windowsSessionTools, false);
  assert.ok(sessionDesks.every(item => !('windowsSessionInstance' in item)));
  await tap('action', { token: one, body: { devices: ['pc01'], kind: 16 }, code: 403 });
  await tap('action', { body: { devices: ['pc01'], kind: 17, value: 101 }, code: 400 });
  await tap('action', { body: { devices: ['pc01', 'pc02'], kind: 16 } });
  await tap('action', { body: { devices: ['pc01'], kind: 17 } });
  const [disconnect] = (await (await desk(one)).json()).tasks;
  assert.equal(disconnect.kind, 16);
  assert.equal(disconnect.windowsSessionInstance, sessionInstance);
  assert.deepEqual((await (await desk(one)).json()).tasks, []);
  assert.deepEqual((await (await desk(two)).json()).tasks, []);
  await desk(two, '/report', { code: 400, body: { id: disconnect.id, success: true, message: 'accepted' } });
  await desk(one, '/report', { code: 204, body: { id: disconnect.id, success: true, message: 'accepted' } });
  await tap('action', { body: { devices: ['pc01'], kind: 17 } });
  const replacement = randomUUID();
  await sessionPulse(replacement);
  assert.deepEqual((await (await desk(one)).json()).tasks, []);
  await tap('action', { body: { devices: ['pc01'], kind: 17 } });
  const [logoff] = (await (await desk(one)).json()).tasks;
  assert.equal(logoff.kind, 17);
  assert.equal(logoff.windowsSessionInstance, replacement);
  await desk(one, '/report', { code: 204, body: { id: logoff.id, success: true, message: 'accepted' } });
  await sessionPulse(replacement, true);
  await tap('action', { body: { devices: ['pc01'], kind: 16 } });
  assert.deepEqual((await (await desk(one)).json()).tasks, []);
  console.log('PASS Windows session actions require a live eligible session and are bound to the original station and session');

  await ping(one);
  assert.equal((await (await tap('web-status')).json()).find(row => row.device === 'pc01').status, 'pending');
  await call('/api/station/pulse', {
    token: one, body: { video: false, management: true, webManagement: true, nativeWebPolicy: true,
      webRevision: createHash('sha256').update('0\n').digest('hex') }
  });
  assert.equal((await (await tap('web-status')).json()).find(row => row.device === 'pc01').status, 'open');
  await ping(one);
  await call('/api/station/pulse', {
    token: one, body: { video: false, webManagement: true, webRevision: 'wrong' }, code: 400
  });

  const base = { web: 0, websites: [], apps: 0, applications: [] };
  const web = { ...base, web: 1, websites: ['school.example', 'https://docs.example/course?a=1'] };
  const apps = { ...base, apps: 2, applications: ['example.exe'] };
  await tap('policy', { code: 204, body: { devices: ['pc01'], settings: web, webOnly: true } });
  await tap('policy', { code: 204, body: { devices: ['pc01'], settings: apps, appsOnly: true } });
  const active = ({ web, websites, apps, applications }) => ({ web, websites, apps, applications });
  assert.deepEqual(active((await (await desk(one)).json()).settings), { ...web, apps: 2, applications: ['example.exe'] });
  assert.deepEqual(active((await (await desk(two)).json()).settings), base);
  await tap('policy', { code: 204, body: { devices: ['pc01'], settings: { ...base, web: 2, blockedWebsites: ['blocked.example'] }, webOnly: true } });
  const blocked = (await (await desk(one)).json()).settings;
  assert.deepEqual(blocked.websites, ['blocked.example']);
  assert.deepEqual(blocked.allowedWebsites, web.websites);
  assert.deepEqual(blocked.blockedApplications, ['example.exe']);
  await tap('policy', { code: 204, body: { devices: ['pc01'], settings: web, webOnly: true } });
  const allowed = (await (await desk(one)).json()).settings;
  assert.deepEqual(allowed.websites, web.websites);
  assert.deepEqual(allowed.blockedWebsites, ['blocked.example']);
  await tap('policy', { code: 400, body: { devices: ['pc01'], settings: { ...web, websites: ['file:///C:/'] } } });
  await tap('policy', { code: 400, body: { devices: ['pc01'], webOnly: true, enabled: true, settings: base } });
  await call('/api/teacher/tools/policy', { token: one, code: 403 });
  await tap('policy', { code: 204, body: { devices: ['pc01', 'pc02'], webOnly: true, enabled: false } });
  assert.deepEqual(active((await (await desk(one)).json()).settings), { ...apps });
  assert.deepEqual(active((await (await desk(two)).json()).settings), base);
  const suspended = (await (await tap('policy')).json()).pc01;
  assert.equal(suspended.webEnabled, false);
  assert.deepEqual(suspended.allowedWebsites, web.websites);
  assert.deepEqual(suspended.blockedWebsites, ['blocked.example']);
  await tap('policy', { code: 204, body: { devices: ['pc01'], settings: suspended, webOnly: true, enabled: true } });
  await tap('policy', { code: 204, body: { devices: ['pc01'], appsOnly: true, enabled: false } });
  assert.deepEqual(active((await (await desk(one)).json()).settings), web);
  const firewallPath = '/api/station/firewall';
  const webStatus = async () => (await (await tap('web-status')).json()).find(row => row.device === 'pc01').status;
  const policyStatus = async () => (await (await tap('policy-status')).json()).find(row => row.device === 'pc01');
  assert.equal(await (await call(firewallPath, { token: one })).json(), false);
  await tap('policy', { code: 204, body: { devices: ['pc01'], webOnly: true, enabled: true, settings: { ...base, web: 3 } } });
  assert.equal(await (await call(firewallPath, { token: one })).json(), true);
  assert.equal(await (await call(firewallPath, { token: two })).json(), false);
  await call(firewallPath, { token: teacher, code: 403 });
  assert.equal(await webStatus(), 'firewall-pending');
  const blockAllRevision = createHash('sha256').update('3\n').digest('hex');
  await call('/api/station/pulse', { token: one, body: {
    video: false, management: true, webManagement: true, nativeWebPolicy: true, webRevision: blockAllRevision
  } });
  assert.equal(await webStatus(), 'native-only');
  await call('/api/station/pulse', { token: one, body: {
    video: false, management: true, webManagement: true, nativeWebPolicy: true,
    webRevision: blockAllRevision, webRuleFailed: true, webIssue: 0
  } });
  assert.equal(await webStatus(), 'failed');
  assert.equal((await policyStatus()).webIssue, 0);
  await call(firewallPath, { token: one, body: { applied: false, failed: true }, code: 204 });
  assert.equal(await webStatus(), 'firewall-failed');
  await call(firewallPath, { token: one, body: {
    applied: false, failed: true, requestedBlock: true, issue: 4
  }, code: 204 });
  assert.equal((await policyStatus()).webIssue, 4);
  await call(firewallPath, { token: one, body: { applied: true, failed: false }, code: 204 });
  assert.equal(await webStatus(), 'firewall-applied');
  await tap('policy', { code: 204, body: { devices: ['pc01'], webOnly: true, enabled: false } });
  assert.equal(await (await call(firewallPath, { token: one })).json(), false);
  assert.equal(await webStatus(), 'firewall-pending');
  await call('/api/station/pulse', { token: one, body: {
    video: false, management: true, webManagement: true, nativeWebPolicy: true,
    webRevision: createHash('sha256').update('0\n').digest('hex')
  } });
  await call(firewallPath, { token: one, body: {
    applied: false, failed: true, requestedBlock: true, issue: 4
  }, code: 204 });
  assert.equal(await webStatus(), 'open');
  await call(firewallPath, { token: one, body: {
    applied: false, failed: true, requestedBlock: false, issue: 6
  }, code: 204 });
  assert.equal(await webStatus(), 'firewall-failed');
  assert.equal((await policyStatus()).webIssue, 6);
  await call(firewallPath, { token: one, body: { applied: false, failed: false }, code: 204 });
  await ping(one);
  await tap('policy', { code: 204, body: { devices: ['pc01'], webOnly: true, enabled: true, settings: web } });

  const logPath = 'web-log/pc01';
  await tap(logPath, { post: true, token: one, code: 403 });
  const log = await (await tap(logPath, { post: true })).json();
  assert.equal((await (await tap(logPath, { post: true })).json()).request, log.request);
  await tap(`web-log/pc02/${log.request}`, { code: 404 });
  await tap(`${logPath}/${log.request}`, { token: two, code: 403 });
  assert.equal((await (await desk(one)).json()).webLogRequest, log.request);
  assert.equal((await (await desk(two)).json()).webLogRequest ?? null, null);
  const leaseWithLog = await (await call('/api/station/firewall/lease', { token: one })).json();
  assert.equal(leaseWithLog.webLogRequest, log.request);
  const entry = { time: new Date().toISOString(), event: 0, issue: 0, hResult: -2147024891, browser: 1,
    step: 3, writer: 1 };
  const browserLog = { request: log.request, source: 0, state: 0, entries: [entry] };
  await desk(two, '/web-log', { body: browserLog, code: 404 });
  await desk(one, '/web-log', { body: { ...browserLog, entries: Array(61).fill(entry) }, code: 400 });
  await desk(one, '/web-log', { body: browserLog, code: 204 });
  let logs = await (await tap(`${logPath}/${log.request}`)).json();
  assert.deepEqual(logs.browser.entries.map(row => ({ ...row, time: new Date(row.time).toISOString() })), browserLog.entries);
  assert.equal(logs.firewall, null);
  assert.equal((await (await desk(one)).json()).webLogRequest ?? null, null);
  await desk(one, '/web-log', { body: { request: log.request, source: 1, state: 1, entries: [] }, code: 204 });
  logs = await (await tap(`${logPath}/${log.request}`)).json();
  assert.equal(logs.firewall.state, 1);
  assert.equal((await (await call('/api/station/firewall/lease', { token: one })).json()).webLogRequest ?? null, null);
  await desk(one, '/web-log', { body: browserLog, code: 404 });
  console.log('PASS teacher-only web log requests, station isolation, bounded entries and partial snapshots');

  const servicePolicy = { ...base, web: 2, websites: ['example.test'] };
  await tap('policy', { code: 204, body: { devices: ['pc01'], webOnly: true, enabled: true, settings: servicePolicy } });
  const served = await (await call('/api/station/firewall/lease', { token: one })).json();
  assert.deepEqual(active(served.browserSettings), servicePolicy);
  const sitePattern = '^https?://([^/@]+@)?([a-zA-Z0-9-]+\\.)*example\\.test\\.?(:[0-9]+)?([/?]|$)';
  const serviceRevision = createHash('sha256').update(`2\n${sitePattern}`).digest('hex');
  await call('/api/station/pulse', { token: one, body: {
    video: false, management: true, webManagement: true, nativeWebPolicy: true,
    webRevision: serviceRevision, webRuleFailed: true, webIssue: 1
  } });
  assert.equal(await webStatus(), 'failed');
  assert.equal((await policyStatus()).webIssue, 8);
  await call(firewallPath, { token: one, body: {
    applied: false, failed: false, requestedBlock: false, browserIssue: 9
  }, code: 204 });
  assert.equal((await policyStatus()).webIssue, 9);
  assert.equal((await (await desk(one)).json()).serviceBrowserWrittenRevision ?? null, null);
  await call(firewallPath, { token: one, body: {
    applied: false, failed: false, requestedBlock: false, browserService: true, browserRevision: serviceRevision
  }, code: 204 });
  assert.equal(await webStatus(), 'native-written');
  const filterStatus = { applied: false, failed: false, requestedBlock: false, browserService: true,
    browserRevision: serviceRevision, filterRevision: serviceRevision };
  await call(firewallPath, { token: one, body: { ...filterStatus, filterRevision: 'invalid' }, code: 400 });
  await call(firewallPath, { token: one, body: { ...filterStatus, filterRevision: '0'.repeat(64) }, code: 204 });
  assert.equal(await webStatus(), 'native-written');
  await call(firewallPath, { token: one, body: { ...filterStatus, browserIssue: 1 }, code: 204 });
  assert.equal(await webStatus(), 'filter-partial');
  await call(firewallPath, { token: one, body: filterStatus, code: 204 });
  assert.equal(await webStatus(), 'filter-applied');
  const written = await (await desk(one)).json();
  assert.equal(written.serviceWebPolicy, true);
  assert.equal(written.serviceBrowserWrittenRevision, serviceRevision);
  const privilegedLog = await (await tap(logPath, { post: true })).json();
  assert.equal((await (await desk(one)).json()).webLogRequest ?? null, null);
  const serviceLog = await (await call('/api/station/firewall/lease', { token: one })).json();
  assert.equal(serviceLog.browserLogRequest, privilegedLog.request);
  assert.equal(serviceLog.webLogRequest, privilegedLog.request);
  console.log('PASS service-managed browser policy takes precedence and provides its own logs');
  await ping(one);
  assert.ok(served.changeToken);
  const waitPath = `/api/station/firewall/changed/${served.changeToken}`;
  // The service and the teacher use separate connections. Don't queue the
  // teacher's POST behind the long poll in a shared HTTP/1.1 connection pool.
  const waiting = new Promise((resolve, reject) => {
    const poll = request(origin + waitPath, {
      agent: false, headers: { Authorization: 'Bearer ' + one }, signal: AbortSignal.timeout(5000)
    }, response => {
      let body = '';
      response.setEncoding('utf8');
      response.on('data', chunk => { body += chunk; });
      response.on('error', reject);
      response.on('end', () => resolve([response.statusCode, body]));
    });
    poll.on('error', reject);
    poll.end();
  });
  await pause(100);
  await tap('policy', { code: 204, body: { devices: ['pc01'], webOnly: true, enabled: true, settings: web } });
  assert.deepEqual(await waiting, [200, 'true']);
  assert.equal(await (await call(waitPath, { token: one })).json(), true);
  assert.notEqual(await webStatus(), 'filter-applied');
  console.log('PASS live web policy notification, stale tokens and station filter revision matching');

  await tap('action', { body: { devices: ['pc01'], kind: 5, value: 35 } });
  const [task] = (await (await desk(one)).json()).tasks;
  assert.equal(task.value, 35);
  assert.deepEqual((await (await desk(one)).json()).tasks, []);
  await desk(two, '/report', { code: 400, body: { id: task.id, success: true, message: 'invalid sender' } });
  await desk(one, '/report', { code: 204, body: { id: task.id, success: true, message: 'Windows accepted' } });
  const rows = await (await tap('recent')).json();
  assert.ok(rows.some(row => row.id === task.id && row.status === 'done'));
  await tap('action', { code: 400, body: { devices: ['pc01'], kind: 0, text: 'file:///C:/Windows/notepad.exe' } });
  await tap('action', { body: { devices: ['pc01'], kind: 4 }, code: 204 });
  assert.ok((await (await tap('recent')).json()).some(row => row.action === 'Wake' && row.status === 'failed'));

  const file = Buffer.alloc(2 * 1024 * 1024 + 31, 'classroom synthetic content\r\n');
  await tap('files?name=lesson.txt&device=pc01', { raw: file });
  const [delivery] = (await (await desk(one)).json()).tasks;
  assert.equal(delivery.text, 'lesson.txt');
  assert.equal(delivery.value, file.length);
  await desk(two, '/files/' + delivery.id, { code: 404 });
  const received = Buffer.from(await (await desk(one, '/files/' + delivery.id)).arrayBuffer());
  assert.deepEqual(received, file);
  await desk(one, '/report', { code: 204, body: { id: delivery.id, success: true, message: 'file verified' } });
  await desk(one, '/files/' + delivery.id, { code: 404 });

  const extended = process.argv.includes('--extended-transfer');
  const pingLargeStation = () => call('/api/station/pulse', { token: one, body: {
    video: false, management: true, wallpaperTools: true, largeFileTransfers: true, extendedFileTransfers: true
  } });
  const pingLimitedStation = () => extended
    ? call('/api/station/pulse', { token: two, body: { video: false, management: true, largeFileTransfers: true } })
    : ping(two);
  await pingLargeStation();
  await pingLimitedStation();
  const rejectedSize = await new Promise((resolve, reject) => {
    const pending = request(origin + '/api/teacher/tools/files?name=too-large.bin&device=pc01', {
      method: 'POST', headers: { Authorization: 'Bearer ' + teacher, 'Content-Length': String(1024 ** 5) },
      signal: AbortSignal.timeout(6000)
    }, response => { response.resume(); resolve(response.statusCode); });
    pending.on('error', reject);
    pending.end();
  });
  assert.equal(rejectedSize, 507, 'Server should reject files larger than available disk space before reading them');
  const mib = 1024 * 1024;
  const largeSize = (extended ? 2112 : process.argv.includes('--full-transfer') ? 1024 : 64) * mib;
  const block = Buffer.alloc(mib, 'large test fixture');
  const sentHash = createHash('sha256');
  async function* uploadBlocks() {
    for (let offset = 0; offset < largeSize; offset += block.length) {
      sentHash.update(block);
      yield block;
    }
  }
  const uploading = fetch(origin + '/api/teacher/tools/files?name=large.bin&device=pc01&device=pc02', {
    method: 'POST', duplex: 'half', headers: { Authorization: 'Bearer ' + teacher, 'Content-Length': String(largeSize) },
    body: uploadBlocks(), signal: AbortSignal.timeout(180000)
  });
  const heartbeat = setInterval(() => { void Promise.all([pingLargeStation(), pingLimitedStation()]).catch(() => {}); }, 2000);
  const posted = await uploading.finally(() => clearInterval(heartbeat));
  assert.equal(posted.status, 200);
  const [largeTask] = (await (await desk(one)).json()).tasks;
  assert.ok(largeTask, JSON.stringify((await (await tap('recent')).json()).slice(0, 2)));
  assert.equal(largeTask.fileBytes ?? largeTask.value, largeSize);
  assert.deepEqual((await (await desk(two)).json()).tasks, []);
  await desk(two, '/files/' + largeTask.id, { code: 404 });
  assert.ok((await (await tap('recent')).json()).some(item => item.action === 'ReceiveFile' && item.device === 'pc02' &&
    item.status === 'failed' && item.detail.includes(extended ? '1 GiB' : '10 MiB')));
  const largeDownload = await fetch(origin + '/api/station/tools/files/' + largeTask.id, {
    headers: { Authorization: 'Bearer ' + one }, signal: AbortSignal.timeout(180000)
  });
  assert.equal(largeDownload.status, 200);
  assert.equal(Number(largeDownload.headers.get('content-length')), largeSize);
  const receivedHash = createHash('sha256');
  for await (const part of largeDownload.body) receivedHash.update(part);
  assert.equal(receivedHash.digest('hex'), sentHash.digest('hex'));
  await desk(one, '/report', { code: 204, body: { id: largeTask.id, success: true, message: 'large file verified' } });
  await desk(one, '/files/' + largeTask.id, { code: 404 });
  await Promise.all([pingLargeStation(), ping(two)]);
  console.log('PASS streamed ' + largeSize / mib + ' MiB with matching SHA-256 and excluded the older station');

  const picture = Buffer.from('89504e470d0a1a0a', 'hex');
  await tap('wallpaper?name=wallpaper.png&device=pc01', { raw: picture, token: one, code: 403 });
  await tap('wallpaper?name=wallpaper.exe&device=pc01', { raw: picture, code: 400 });
  await tap('wallpaper?name=wallpaper.png&device=pc01&folder=Desktop', { raw: picture, code: 400 });
  await tap('wallpaper?name=wallpaper.png&device=pc01&device=pc02', { raw: picture });
  const [background] = (await (await desk(one)).json()).tasks;
  assert.equal(background.kind, 10);
  assert.equal(background.text, 'wallpaper.png');
  assert.deepEqual((await (await desk(two)).json()).tasks, []);
  await desk(two, '/files/' + background.id, { code: 404 });
  assert.deepEqual(Buffer.from(await (await desk(one, '/files/' + background.id)).arrayBuffer()), picture);
  await desk(one, '/report', { code: 204, body: { id: background.id, success: true, message: 'wallpaper fixture' } });
  assert.ok((await (await tap('recent')).json()).some(item => item.action === 'SetWallpaper' && item.device === 'pc02' && item.status === 'failed'));

  const waveform = randomAudioFixture();
  await desk(one, '/audio', { body: waveform, code: 409 });
  assert.deepEqual(await (await tap('audio/pc01?after=0')).json(), []);
  assert.equal((await (await desk(one)).json()).listen, true);
  assert.equal((await (await desk(two)).json()).listen, false);
  await desk(two, '/audio', { body: waveform, code: 409 });
  await desk(one, '/audio', { body: waveform, code: 204 });
  const [frame] = await (await tap('audio/pc01?after=0')).json();
  assert.equal(frame.data, waveform.data);
  assert.deepEqual(await (await tap('audio/pc01?after=' + frame.id)).json(), []);
  await tap('audio/stop', { post: true, code: 204 });
  await desk(one, '/audio', { body: waveform, code: 409 });
  await stop();
  await start();
  teacher = await login();
  assert.equal((await viewNotice(two)).id, urgent.id);
  assert.equal((await statusOf(urgent.id, 'pc01')).stage, 2);
  await call(noticePath + '/' + urgent.id + '/cancel', { token: teacher, post: true, code: 204 });
  assert.equal(await viewNotice(two), null);
  assert.equal((await statusOf(urgent.id, 'pc02')).stage, 5);
  assert.equal((await statusOf(urgent.id, 'pc01')).stage, 2);
  const persisted = (await (await tap('policy/pc01')).json());
  assert.equal(persisted.web, 1);
  assert.equal(persisted.appsEnabled, false);
  assert.equal((await (await desk(one)).json()).settings.apps, 0);
  await tap('policy', { code: 204, body: { devices: ['pc01'], settings: persisted, appsOnly: true, enabled: true } });
  assert.deepEqual(active((await (await desk(one)).json()).settings), { ...web, apps: 2, applications: ['example.exe'] });
  const sourcePath = '/api/teacher/student-source';
  await call(sourcePath, { token: one, code: 403 });
  assert.equal((await (await call(sourcePath, { token: teacher })).json()).mode, 'legacy');
  await call(sourcePath + '/api', { token: teacher, code: 400,
    body: { endpoint: 'http://district.example/lookup', apiKey: 'test-only' } });
  const configured = (await (await call(sourcePath + '/api', { token: teacher,
    body: { endpoint: 'https://district.example/lookup', apiKey: 'test-only' } })).json());
  assert.deepEqual(configured, { mode: 'api', endpoint: 'https://district.example/lookup', hasKey: true, count: 0 });
  await call(sourcePath + '/api', { token: teacher, code: 400,
    body: { endpoint: 'https://other.example/lookup' } });
  await call(sourcePath + '/roster?format=csv', { token: one, code: 403,
    raw: 'studentCode,prefix,firstName,lastName,classroom\n00042,,Test,Student,6/1\n' });
  const upload = await call(sourcePath + '/roster?format=csv', { token: teacher,
    raw: 'studentCode,prefix,firstName,lastName,classroom\n00042,,Test,Student,6/1\n' });
  assert.equal((await upload.json()).count, 1);
  const loginFromRoster = await call('/api/station/login', { token: one, body: { studentId: '00042' } });
  assert.equal((await loginFromRoster.json()).user, '00042');
  await call('/api/station/login', { token: one, code: 404, body: { studentId: '42' } });
  console.log('PASS Windows server HTTP: role and station isolation, screen notices and receipts, persistent policies, roster source management and sign-in, wallpaper delivery, 2 MB file, audio lease');
} finally {
  await stop();
  await rm(lab, { recursive: true, force: true });
}

function randomAudioFixture() {
  return { id: 0, rate: 48000, channels: 2, data: Buffer.alloc(4800, 80).toString('base64') };
}
