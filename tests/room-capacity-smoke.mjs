import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { randomBytes, randomUUID } from 'node:crypto';
import { once } from 'node:events';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { Agent, request } from 'node:https';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { setTimeout as pause } from 'node:timers/promises';

const exe = resolve(process.argv[2] ?? 'src/Server/bin/Debug/net10.0/Classroom.Server.exe');
const lab = await mkdtemp(join(tmpdir(), 'slc-capacity-'));
const file = name => join(lab, name);
const json = async name => JSON.parse(await readFile(file(name + '.json'), 'utf8'));
const secret = () => randomBytes(32).toString('hex');
const password = secret();
const roomName = 'SNC-test';
const socket = createServer().listen(0, '127.0.0.1');
await once(socket, 'listening');
const origin = 'https://127.0.0.1:' + socket.address().port;
socket.close();
const env = { ...process.env, CLASSROOM_CONFIG: file('server.json'), CLASSROOM_CERT_PASSWORD: password,
  CLASSROOM_ROOM_NAME: roomName, CLASSROOM_MANAGED_LAN: 'loopback', STUDENT_LOOKUP_API_KEY: '' };
const options = { env, windowsHide: true, stdio: 'ignore' };
let server, agent;
function api(path, token, body, expected = 200) {
  return new Promise((done, fail) => {
    const headers = { 'Content-Type': 'application/json' };
    if (token) headers.Authorization = 'Bearer ' + token;
    const req = request(origin + path, { method: body ? 'POST' : 'GET', agent, headers }, res => {
      let text = '';
      res.setEncoding('utf8');
      res.on('data', data => { text += data; });
      res.on('end', () => {
        if (res.statusCode !== expected) return fail(new Error(path + ' returned ' + res.statusCode + ', expected ' + expected));
        try { done(text ? JSON.parse(text) : null); } catch (error) { fail(error); }
      });
    });
    req.on('error', fail);
    req.setTimeout(15000, () => req.destroy(new Error('request timeout')));
    req.end(JSON.stringify(body));
  });
}
async function start() {
  server = spawn(exe, [], options);
  for (let i = 0; i < 80; i++) {
    try { await api('/health'); return; } catch (err) {
      if (i === 79 || server.exitCode !== null) throw err;
      await pause(100);
    }
  }
}
async function stop() {
  if (server && server.exitCode === null && !server.killed) {
    const exit = once(server, 'exit');
    server.kill();
    await exit;
  }
}
try {
  const init = (dir, n) => execFileSync(exe, ['--initialize', dir, origin, String(n)], options);
  init(file('fresh'), 100);
  assert.equal((await json('fresh/pc100')).deviceId, 'pc100');
  init(lab, 30);
  const first = await json('server');
  first.studentIds = Array.from({ length: 100 }, (_, i) => String(10001 + i));
  await writeFile(file('server.json'), JSON.stringify(first));
  const legacy = { pc01: { id: randomUUID(), keyHash: first.devices[0].keyHash, pairedAt: new Date().toISOString() } };
  await writeFile(file('activity.pairings.json'), JSON.stringify(legacy));
  const expand = () => execFileSync(exe, ['--expand-room', file('server.json')], options);
  expand();
  const expanded = await json('server');
  assert.equal(expanded.devices.length, 100);
  assert.deepEqual({ ...expanded, devices: expanded.devices.slice(0, 30) }, first);
  expand();
  assert.deepEqual(await json('server'), expanded);
  assert.deepEqual(await json('activity.pairings'), legacy);
  console.log('PASS fresh room and repeat upgrade 30 -> 100 with original settings and pairing');
  execFileSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', `
    $ErrorActionPreference='Stop'
    $key=[Security.Cryptography.RSA]::Create(2048)
    $req=[Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=localhost',$key,'SHA256',[Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $names=[Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $names.AddIpAddress([Net.IPAddress]::Loopback)
    $req.CertificateExtensions.Add($names.Build())
    $cert=$req.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-1),[DateTimeOffset]::UtcNow.AddHours(1))
    [IO.File]::WriteAllBytes('server.pfx',$cert.Export('Pfx',$env:CLASSROOM_CERT_PASSWORD))
    [IO.File]::WriteAllText('root.pem',$cert.ExportCertificatePem())
  `], { ...options, cwd: lab });
  agent = new Agent({ ca: await readFile(file('root.pem')), maxSockets: 100, keepAlive: true });
  await start();
  const credentials = (await json('credentials')).teacher;
  const owner = (await api('/api/teacher/login', null, credentials)).token;
  const teacher = (path, body, code) => api('/api/teacher/' + path, owner, body, code);
  const old = await json('pc01');
  await api('/api/station/connection', 'pc01.' + old.deviceKey);
  await teacher('pairings/pc01/release', { pairingId: legacy.pc01.id }, 204);
  const requests = Array.from({ length: 100 }, (_, i) =>
    ({ roomName, computerName: 'SNC-HOST', stationName: 'seat-' + i, secret: secret() }));
  const enroll = (input, expected) => api('/api/enrollment/discover', null, input, expected);
  const pending = await Promise.all(requests.map(input => enroll(input)));
  assert.equal(new Set(pending.map(item => item.id)).size, 100);
  assert.equal((await enroll(requests[0])).id, pending[0].id);
  assert.equal((await teacher('enrollment')).length, 100);
  await enroll({ ...requests[0], secret: secret() }, 429);
  console.log('PASS 100 pending requests on one IP, one host, duplicate retry and 101st rejected');
  const tokens = [];
  for (const [i, item] of pending.entries()) {
    await teacher('enrollment/' + item.id, { approve: true }, 204);
    const profile = await api('/api/enrollment/' + item.id + '/claim', requests[i].secret, {});
    assert.equal(profile.deviceId, 'pc' + String(i + 1).padStart(2, '0'));
    tokens.push(profile.deviceId + '.' + profile.deviceKey);
  }
  const extra = await enroll({ ...requests[0], secret: secret() });
  await teacher('enrollment/' + extra.id, { approve: true }, 409);
  const login = (device, student, status) =>
    api('/api/station/login', tokens[device], { studentId: first.studentIds[student] }, status);
  const logout = (device, sessionId) => api('/api/station/logout', tokens[device], { sessionId }, 204);
  const race = await Promise.all([0, 1].map(async device => {
    try { return await login(device, 0); }
    catch (error) { assert.match(error.message, /returned 409,/); return null; }
  }));
  assert.equal(race.filter(Boolean).length, 1);
  const winner = race.findIndex(Boolean);
  const original = race[winner].id;
  await api('/api/station/pulse', tokens[winner], { sessionId: null, video: false });
  const device = tokens[winner].split('.')[0];
  const conflict = () => login(1 - winner, 0, 409);
  assert.deepEqual(await conflict(), { stationName: device.toUpperCase() });
  assert.equal(await login(winner, 1, 409), null);
  await api('/api/station/pulse', tokens[winner], { sessionId: original, video: false, stationName: 'SNC-07' });
  assert.deepEqual(await conflict(), { stationName: 'SNC-07' });
  const seat = async () => (await teacher('desks')).find(d => d.id === device);
  const pairingId = (await seat()).pairingId;
  const rename = name => teacher('pairings/' + device + '/name', { pairingId, name }, 204);
  await rename('โต๊ะหน้าห้อง 07');
  assert.equal((await seat()).name, 'โต๊ะหน้าห้อง 07');
  assert.deepEqual(await conflict(), { stationName: (await seat()).name });
  await rename(null);
  assert.deepEqual(await conflict(), { stationName: 'SNC-07' });
  console.log('PASS duplicate login returns only current seat label, including Thai admin rename and reset');
  const retries = await Promise.all([login(winner, 0), login(winner, 0)]);
  assert.ok(retries.every(s => s.id === original));
  assert.equal((await teacher('history?student=10001&type=login')).length, 1);
  await logout(1 - winner, original);
  await login(1 - winner, 0, 409);
  await logout(winner, original);
  console.log('PASS concurrent login, delayed waiting pulse, retry deduplication and logout isolation');
  const sessions = await Promise.all(tokens.map((_, i) => login(i, i)));
  assert.notEqual(sessions[0].id, original);
  await logout(winner, original);
  const pulse = (token, i) => api('/api/station/pulse', token, { sessionId: sessions[i].id, video: false, presentationModes: true });
  assert.ok((await Promise.all(tokens.map(pulse))).every(s => s.sessionRejected === false));
  const desks = await teacher('desks');
  assert.equal(desks.filter(d => d.online).length, 100);
  assert.equal(new Set(desks.map(d => d.student)).size, 100);
  const seats = (await teacher('workflow/map')).seats;
  assert.equal(seats.length, 100);
  assert.equal(seats[99].device, 'pc100');
  const ids = desks.map(d => d.id);
  await teacher('plan', { desks: ids, broadcast: true, broadcastTargets: ids }, 204);
  const states = await Promise.all(tokens.map(pulse));
  assert.ok(states.every(s => s.broadcast && s.capture === 'preview'));
  await api('/api/media/ticket', tokens[99], { path: 'desk-pc100', action: 'publish' });
  console.log('PASS PC01..PC100 approved, logged in and online with broadcast plan and PC100 media authorization');
  await stop();
  await start();
  await Promise.all(tokens.map(token => api('/api/station/connection', token)));
  assert.ok((await Promise.all(tokens.map(pulse))).every(s => !s.sessionRejected));
  await logout(1, sessions[1].id);
  assert.deepEqual(await login(1, 0, 409), { stationName: 'PC01' });
  console.log('PASS 100 live sessions restored after restart, duplicate still rejected');
  await pause(12300);
  const replacement = await login(1, 0);
  assert.equal((await pulse(tokens[0], 0)).sessionRejected, true);
  await logout(0, sessions[0].id);
  assert.deepEqual(await login(0, 0, 409), { stationName: 'PC02' });
  await logout(1, replacement.id);
  await login(0, 0);
  console.log('PASS disconnected owner expires, stale pulse and logout cannot reclaim a transferred ID');
} finally {
  agent?.destroy();
  await stop();
  await rm(lab, { recursive: true, force: true, maxRetries: 3 });
}
