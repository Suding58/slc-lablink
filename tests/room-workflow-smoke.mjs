import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { setTimeout as pause } from 'node:timers/promises';

const exe = resolve(process.argv[2] ?? 'src/Server/bin/Release/net10.0/Classroom.Server.exe');
const root = resolve(tmpdir());
const lab = await mkdtemp(join(root, 'slc-workflow-'));
const socket = createServer();
await new Promise(done => socket.listen(0, '127.0.0.1', done));
const origin = 'http://127.0.0.1:' + socket.address().port;
await new Promise(done => socket.close(done));
let server;

const launch = (args, env = process.env) => spawn(exe, args, { env, windowsHide: true, stdio: 'ignore' });
const finished = child => new Promise((done, fail) => {
  child.once('exit', done);
  child.once('error', fail);
});
async function start() {
  server = launch([], { ...process.env, CLASSROOM_CONFIG: join(lab, 'server.json'), STUDENT_LOOKUP_API_KEY: '' });
  for (let attempt = 0; attempt < 75; attempt++) {
    try { if ((await fetch(origin + '/health')).ok) return; } catch {}
    if (server.exitCode !== null) throw new Error('Test server exited.');
    await pause(100);
  }
  throw new Error('Test server did not start.');
}
async function stop() {
  if (server?.exitCode === null && server?.signalCode === null) {
    const exit = finished(server);
    server.kill();
    await exit;
  }
}
async function call(path, token, { json, bytes, expected = 200 } = {}) {
  const headers = token ? { Authorization: 'Bearer ' + token } : {};
  if (json !== undefined) headers['content-type'] = 'application/json';
  const response = await fetch(origin + path, {
    headers, method: json !== undefined || bytes !== undefined ? 'POST' : 'GET',
    body: bytes ?? (json === undefined ? undefined : JSON.stringify(json)), signal: AbortSignal.timeout(5000)
  });
  assert.equal(response.status, expected, path + ': ' + await response.clone().text());
  if (response.status === 204) return null;
  return response.headers.get('content-type')?.includes('application/json') ? response.json() : response.text();
}
const config = async name => JSON.parse(await readFile(join(lab, name + '.json'), 'utf8'));

try {
  assert.equal(await finished(launch(['--initialize', lab, origin, '3'])), 0);
  const credentials = (await config('credentials')).teacher;
  const tokens = await Promise.all(['pc01', 'pc02'].map(async id => {
    const device = await config(id);
    return device.deviceId + '.' + device.deviceKey;
  }));
  const [one, two] = tokens;
  const configured = await config('server');
  const fixturePairings = Object.fromEntries(configured.devices.filter(device => device.id !== 'pc03')
    .map(device => [device.id, { id: randomUUID(), keyHash: device.keyHash, pairedAt: new Date().toISOString() }]));
  await writeFile(join(lab, 'activity.pairings.json'), JSON.stringify(fixturePairings));
  await start();
  const login = async () => (await call('/api/teacher/login', null, { json: credentials })).token;
  let admin = await login();
  const teacher = (path, options) => call('/api/teacher/workflow' + path, admin, options);
  const station = (path, token, options) => call('/api/station/workflow' + path, token, options);
  const pulse = token => call('/api/station/pulse', token, { json: { video: false, management: true, lockControls: true, workflow: true } });
  await Promise.all(tokens.map(pulse));
  const deskList = await call('/api/teacher/desks', admin);
  const d1 = deskList.find(desk => desk.id === 'pc01');
  const d2 = deskList.find(desk => desk.id === 'pc02');
  assert.ok(d1?.pairingId && d2?.pairingId);
  await call('/api/teacher/workflow/seats', one, { expected: 403 });
  const seat1 = { device: 'pc01', pairing: d1.pairingId, row: 0, column: 1, issue: 'เมาส์เสีย' };
  const seat2 = { device: 'pc02', pairing: d2.pairingId, row: 0, column: 1 };
  await teacher('/seats', { json: [seat1], expected: 204 });
  await teacher('/seats', { json: [seat2], expected: 409 });
  await teacher('/seats', { json: [{ ...seat1, row: 1 }, seat2], expected: 204 });
  assert.equal((await call('/api/teacher/desks', admin)).find(desk => desk.id === 'pc01').serviceIssue, seat1.issue);
  assert.equal((await teacher('/seats')).find(seat => seat.device === 'pc01').row, 1);
  console.log('PASS paired seat move, collision checks and maintenance flag');

  await station('/help', one, { json: {}, expected: 204 });
  await station('/help', two, { json: {}, expected: 204 });
  await station('/help', one, { json: {}, expected: 204 });
  const tickets = await teacher('/help');
  assert.deepEqual(tickets.map(ticket => ticket.device), ['pc01', 'pc02']);
  await teacher('/help/' + tickets[0].id, { json: {}, expected: 204 });
  assert.deepEqual((await teacher('/help')).map(ticket => ticket.device), ['pc02']);
  console.log('PASS help queue is ordered, de-duplicated and resolvable');

  const round = await teacher('/collections', { json: { title: 'งานทดสอบ', devices: ['pc01'] } });
  const upload = '/collections/' + round.id + '?name=assignment.txt';
  assert.equal((await station('/collections', one))[0].id, round.id);
  assert.deepEqual(await station('/collections', two), []);
  await station(upload, two, { bytes: 'assignment', expected: 404 });
  const file = await station(upload, one, { bytes: 'assignment' });
  await station(upload, one, { bytes: 'duplicate', expected: 409 });
  const download = '/api/teacher/workflow/collections/' + round.id + '/files/' + file.id;
  await call(download, one, { expected: 403 });
  assert.equal(await call(download, admin), 'assignment');
  await teacher('/collections/' + round.id + '/close', { json: {}, expected: 204 });
  assert.deepEqual(await station('/collections', one), []);
  console.log('PASS targeted upload, one submission, authorized download and close');

  const base = { web: 2, websites: ['test.invalid'], apps: 0, applications: [] };
  await call('/api/teacher/tools/policy', admin, { json: { devices: ['pc01'], settings: base, webOnly: true, enabled: true }, expected: 204 });
  await call('/api/teacher/tools/policy', admin, { json: { devices: ['pc01'], settings: { ...base, web: 3, websites: [] },
    webOnly: true, enabled: true, durationSeconds: 10 }, expected: 204 });
  const tools = await call('/api/station/tools', one);
  assert.equal(tools.settings.web, 3);
  assert.equal(tools.webLease.restore.web, 2);
  const firewall = await call('/api/station/firewall/lease', one);
  assert.equal(firewall.enabled, true);
  assert.equal(firewall.restore, false);
  const lock = async () => call('/api/teacher/plan', admin, { json: { desks: [], control: false, broadcast: false,
    locks: [{ device: 'pc01', locks: 2, restore: 4, expires: new Date(Date.now() + 10_000).toISOString() }] }, expected: 204 });
  await lock();
  assert.equal((await pulse(one)).restoreLocks, 4);
  assert.ok((await pulse(one)).lockSeconds > 0);

  const request = (action, devices) => teacher('/power', { json: { action, devices, seconds: action === null ? 0 : 10 } });
  const wakeMac = '/api/teacher/tools/wake-mac/pc01';
  const macChange = { pairingId: d1.pairingId, mac: '02:AA:BB:CC:DD:01' };
  await call(wakeMac, one, { json: macChange, expected: 403 });
  await call(wakeMac, admin, { json: { ...macChange, pairingId: randomUUID() }, expected: 409 });
  await call(wakeMac, admin, { json: { ...macChange, mac: 'FF:FF:FF:FF:FF:FF' }, expected: 400 });
  await call(wakeMac, admin, { json: macChange, expected: 204 });
  const wakeDesk = (await call('/api/teacher/desks', admin)).find(item => item.id === 'pc01');
  assert.equal(wakeDesk.wakeMac, '02AABBCCDD01');
  assert.equal(wakeDesk.wakeSupported, true);
  await station('/power/service', two);
  const [cancelled] = await request(2, ['pc01']);
  const [reboot] = await request(3, ['pc02']);
  assert.equal(cancelled.serviceManaged, false);
  assert.equal(reboot.serviceManaged, true);
  const claim = '/power/' + reboot.id + '/claim';
  const serviceClaim = '/power/service/' + reboot.id + '/claim';
  await station(claim, two, { json: {}, expected: 409 });
  await station(claim, one, { json: {}, expected: 409 });
  await station(serviceClaim, two, { json: {}, expected: 409 });
  assert.ok((await pulse(one)).power?.secondsLeft > 0);
  assert.equal((await request(null, ['pc01']))[0].status, 'cancelled');
  assert.equal((await pulse(one)).power, null);
  const [shutdown] = await request(2, ['pc01']);
  await pause(10_300);
  const [afterOne, afterTwo] = await Promise.all(tokens.map(pulse));
  assert.equal(afterOne.lockSeconds, null);
  assert.equal(afterTwo.power?.secondsLeft, 0);
  assert.equal((await station('/power/service', two)).order.id, reboot.id);
  assert.equal((await station('/power/service', one)).order, null);
  await station('/power/' + cancelled.id + '/claim', one, { json: {}, expected: 409 });
  await station(claim, two, { json: {}, expected: 409 });
  await station(serviceClaim, one, { json: {}, expected: 409 });
  assert.equal(await station(serviceClaim, two, { json: {} }), 3);
  await station(serviceClaim, two, { json: {}, expected: 409 });
  await station('/power/report', two, { json: { id: reboot.id, success: true }, expected: 204 });
  assert.equal(await station('/power/' + shutdown.id + '/claim', one, { json: {} }), 2);
  await station('/power/report', one, { json: { id: shutdown.id, success: true, windowsError: 1314 }, expected: 400 });
  await station('/power/report', one, { json: { id: shutdown.id, success: false, windowsError: 1314 }, expected: 204 });
  const powerResults = await teacher('/power');
  assert.equal(powerResults.find(order => order.id === reboot.id).status, 'submitted');
  assert.equal(powerResults.find(order => order.id === shutdown.id).status, 'failed');
  assert.equal(powerResults.find(order => order.id === shutdown.id).windowsError, 1314);
  assert.equal((await call('/api/station/tools', one)).settings.web, 2);
  assert.equal((await call('/api/station/firewall/lease', one)).enabled, false);
  console.log('PASS power countdown, cancellation, one-time claim, and web/lock lease expiry');

  await stop();
  await start();
  admin = await login();
  assert.equal((await teacher('/seats')).length, 2);
  assert.equal((await teacher('/help')).length, 1);
  assert.equal(await call(download, admin), 'assignment');
  assert.deepEqual(await teacher('/power'), []);
  assert.equal((await call('/api/teacher/desks', admin)).find(desk => desk.id === 'pc01').wakeMac, '02AABBCCDD01');
  await call(wakeMac, admin, { json: { ...macChange, mac: null }, expected: 204 });
  assert.equal((await call('/api/teacher/desks', admin)).find(desk => desk.id === 'pc01').wakeMac, null);
  console.log('PASS seat, help and file data survive server restart, power orders do not');

  await call('/api/teacher/workflow/map', one, { expected: 403 });
  const originalMap = await teacher('/map');
  assert.equal(originalMap.settings.columns, 5);
  assert.equal(originalMap.settings.doors, null);
  assert.equal(originalMap.seats.find(seat => seat.device === 'pc01').row, 1);

  const draft = {
    ...originalMap,
    settings: { rows: 4, columns: 8, front: 3, grouping: 1, administratorDock: null,
      aisles: [{ row: 0, column: 3 }, { row: 1, column: 3 }], administrator: { row: 0, column: 7 },
      doors: [{ row: 0, column: 2 }, { row: 3, column: 7 }] },
    seats: originalMap.seats.map(seat => seat.device === 'pc02' ? { ...seat, row: 2, column: 7 } : { ...seat, issue: '' })
  };
  const settingsWith = settings => ({ ...draft, settings: { ...draft.settings, ...settings } });
  await teacher('/map', { json: settingsWith({ administrator: { row: 0, column: 3 } }), expected: 400 });
  await teacher('/map', { json: settingsWith({ columns: 3 }), expected: 400 });
  await teacher('/map', { json: settingsWith({ aisles: [{ row: 2, column: 7 }] }), expected: 400 });
  await teacher('/map', { json: settingsWith({ doors: [{ row: 1, column: 2 }] }), expected: 400 });
  await teacher('/map', { json: settingsWith({ doors: [{ row: 0, column: 3 }] }), expected: 400 });
  await teacher('/map', { json: settingsWith({ doors: [{ row: 2, column: 7 }] }), expected: 400 });
  await teacher('/map', { json: settingsWith({ doors: [{ row: 0, column: 7 }] }), expected: 400 });
  await teacher('/map', { json: settingsWith({ doors: [{ row: 0, column: 2 }, { row: 0, column: 2 }] }), expected: 400 });
  const savedMap = await teacher('/map', { json: draft });
  assert.deepEqual(savedMap.settings, draft.settings);
  assert.equal(savedMap.seats.find(seat => seat.device === 'pc01').issue, 'เมาส์เสีย');
  assert.equal(savedMap.seats.find(seat => seat.device === 'pc02').column, 7);
  await teacher('/map', { json: draft, expected: 409 });
  console.log('PASS editable map preserves legacy seats, validates aisle, door and desk positions and rejects stale saves');

  const compact = await teacher('/map', {
    json: { ...savedMap, settings: { ...savedMap.settings, rows: 2, columns: 3, aisles: [],
      doors: [{ row: 0, column: 2 }], administrator: null },
      seats: savedMap.seats.map(seat => seat.device === 'pc02' ? { ...seat, row: -1, column: -1 } : seat) }
  });
  assert.equal(compact.seats.find(seat => seat.device === 'pc02').row, -1);
  const noted = await teacher('/seat-issue', {
    json: { device: 'pc02', pairing: compact.seats.find(seat => seat.device === 'pc02').pairing, issue: 'รอตั้งโต๊ะ' }
  });
  assert.equal(noted.seats.find(seat => seat.device === 'pc02').row, -1);
  assert.equal(noted.seats.find(seat => seat.device === 'pc02').issue, 'รอตั้งโต๊ะ');
  const expanded = await teacher('/map', {
    json: { ...noted, settings: savedMap.settings,
      seats: noted.seats.map(seat => seat.device === 'pc02' ? { ...seat, row: 2, column: 7 } : seat) }
  });

  const administratorDock = { side: 3, alignment: 2 };
  await teacher('/map', {
    json: { ...expanded, settings: { ...expanded.settings, administratorDock } }, expected: 400
  });
  await teacher('/map', {
    json: { ...expanded, settings: { ...expanded.settings, administrator: null,
      administratorDock: { side: 7, alignment: 1 } } }, expected: 400
  });
  const outside = await teacher('/map', {
    json: { ...expanded, settings: { ...expanded.settings, grouping: 2, administrator: null, administratorDock } }
  });
  assert.deepEqual(outside.settings.administratorDock, administratorDock);
  assert.equal(outside.settings.grouping, 2);
  assert.equal(outside.settings.rows, expanded.settings.rows);
  assert.equal(outside.settings.columns, expanded.settings.columns);
  assert.deepEqual(outside.seats, expanded.seats);

  await stop();
  await start();
  admin = await login();
  assert.deepEqual(await teacher('/map'), outside);
  assert.equal((await call('/api/teacher/desks', admin)).find(desk => desk.id === 'pc02').serviceIssue, 'รอตั้งโต๊ะ');
  console.log('PASS resizing, issue updates, both selection axes and a separate administrator position persist after restart');
} finally {
  await stop();
  if (dirname(resolve(lab)) === root) await rm(lab, { recursive: true, force: true });
}
