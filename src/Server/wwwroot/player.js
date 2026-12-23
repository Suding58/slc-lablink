const grid = document.getElementById('grid');
const focus = document.getElementById('focus');
const empty = document.getElementById('empty');
const emptyTitle = document.getElementById('emptyTitle');
const emptyHint = document.getElementById('emptyHint');
const tileMenu = document.getElementById('tileMenu');
const tileMenuTitle = document.getElementById('tileMenuTitle');
const feeds = new Map();
let visibleDesks = null;
let selectedDesk = null;
let viewerStatus = null;
let menuFeed = null;
const presentation = new URLSearchParams(location.search).has('presentation');
document.documentElement.classList.toggle('presentation', presentation);

function post(message) {
  window.chrome?.webview?.postMessage(message);
}

function isStationViewer(feed) {
  return feed.spec.focus && feed.spec.id !== 'teacher';
}

function waitingState(feed) {
  return feed.snapshot?.width ? 'cached' : feed.hadImage ? 'stale' : 'waiting';
}

function rememberFrame(feed, source, width, height, force = false) {
  if (!feed.snapshot || !width || !height) return;
  const now = performance.now();
  if (!force && now < feed.nextSnapshot) return;
  const scale = Math.min(1, (presentation ? 1920 : 480) / Math.max(width, height));
  const w = Math.max(1, Math.round(width * scale));
  const h = Math.max(1, Math.round(height * scale));
  if (feed.snapshot.width !== w || feed.snapshot.height !== h) {
    feed.snapshot.width = w;
    feed.snapshot.height = h;
  }
  feed.nextSnapshot = now + (presentation ? 350 : 800);
  try {
    feed.snapshot.getContext('2d', { alpha: false })?.drawImage(source, 0, 0, w, h);
  } catch {
    // A detached video or lost canvas must not break the next frame callback or reconnect.
    feed.snapshot.width = 0;
  }
}

function state(feed, value) {
  const changed = feed.state !== value;
  feed.state = value;
  feed.node.dataset.state = value;
  const hasImage = value === 'live' || value === 'fallback';
  if (!hasImage) feed.cursorPoint = null;
  feed.liveDot.hidden = !hasImage;
  feed.liveDot.title = value === 'fallback' ? 'กำลังแสดงภาพสำรอง' : 'กำลังแสดงภาพสด';
  feed.liveDot.setAttribute('aria-label', feed.liveDot.title);
  if (feed.snapshot) {
    feed.snapshot.hidden = value !== 'cached';
    feed.snapshotLabel.hidden = feed.snapshot.hidden;
  }
  drawCursor(feed);
  feed.badge.hidden = hasImage || value === 'cached';
  if (!feed.badge.hidden) {
    const offline = value === 'offline';
    const stale = value === 'stale';
    const disabled = value === 'disabled';
    const protectedDesktop = value === 'protected';
    const focused = feed.spec.focus && viewerStatus;
    feed.badge.dataset.tone = focused ? viewerStatus.tone : offline || disabled ? 'offline' : 'waiting';
    feed.badgeIcon.firstElementChild.setAttribute('href', 'player-menu-icons.svg#' + (offline || disabled ? 'monitor-off' : 'clock-circle'));
    feed.badgeTitle.textContent = protectedDesktop ? 'Windows พักภาพและการควบคุม' : focused ? viewerStatus.title : offline ? 'เครื่องออฟไลน์' :
      disabled ? 'ปิดภาพสด' : stale ? 'ออนไลน์ · ภาพหยุดอัปเดต' : 'ออนไลน์ · รอภาพ';
    feed.badgeDetail.textContent = protectedDesktop ? 'ตรวจหน้าจอที่เครื่องผู้ใช้ เช่น UAC หรือหน้าล็อก Windows' : focused ? viewerStatus.detail :
      offline ? feed.spec.lastSeenLabel ?? '' : disabled ? '' : feed.spec.captureError ??
      (stale ? 'เคยได้รับภาพแล้ว กำลังลองเชื่อมต่อภาพใหม่' : 'ยังไม่ได้รับภาพจากเครื่องนี้');
  }
  if (changed) post({ kind: 'state', id: feed.spec.id, state: value });
}

function closeTileMenu(restoreFocus = false) {
  if (restoreFocus) menuFeed?.video.focus({ preventScroll: true });
  tileMenu.hidden = true;
  menuFeed = null;
}

function openTileMenu(feed, x, y) {
  menuFeed = feed;
  tileMenuTitle.textContent = feed.spec.label;
  tileMenu.hidden = false;
  tileMenu.style.left = Math.max(6, Math.min(x, document.documentElement.clientWidth - tileMenu.offsetWidth - 6)) + 'px';
  tileMenu.style.top = Math.max(6, Math.min(y, document.documentElement.clientHeight - tileMenu.offsetHeight - 6)) + 'px';
  tileMenu.querySelector('button').focus({ preventScroll: true });
}

tileMenu.addEventListener('click', event => {
  const kind = event.target.closest('button')?.dataset.action;
  if (!menuFeed || !kind) return;
  post({ kind, id: menuFeed.spec.id });
  closeTileMenu(kind === 'open');
});
document.addEventListener('pointerdown', event => {
  if (menuFeed && !tileMenu.contains(event.target)) closeTileMenu();
});
document.addEventListener('keydown', event => {
  if (!menuFeed || event.key !== 'Escape') return;
  event.preventDefault();
  closeTileMenu(true);
});
window.addEventListener('scroll', () => closeTileMenu(), { passive: true });
window.addEventListener('blur', () => closeTileMenu());

function disposeConnection(feed) {
  if (presentation && feed.state === 'live' && feed.video.readyState >= 2)
    rememberFrame(feed, feed.video, feed.video.videoWidth, feed.video.videoHeight, true);
  if (feed.cancel) feed.cancel.abort();
  if (feed.pc) feed.pc.close();
  feed.pc = null;
  feed.receiver = null;
  feed.stats = null;
  feed.video.srcObject = null;
  feed.reportedSize = '';
  if (feed.session) closeMediaSession(feed.session);
  feed.session = null;
}

function closeMediaSession({ url, token }) {
  void fetch(url, { method: 'DELETE', headers: { Authorization: 'Bearer ' + token } }).catch(() => {});
}

async function waitForIce(pc, signal) {
  if (pc.iceGatheringState === 'complete') return;
  await new Promise((resolve, reject) => {
    const timer = setTimeout(() => finish(new Error('ICE gathering timeout')), 3500);
    const change = () => { if (pc.iceGatheringState === 'complete') finish(); };
    const abort = () => finish(new Error('Closed'));
    const finish = error => {
      clearTimeout(timer);
      pc.removeEventListener('icegatheringstatechange', change);
      signal.removeEventListener('abort', abort);
      if (error) reject(error);
      else resolve();
    };
    pc.addEventListener('icegatheringstatechange', change);
    signal.addEventListener('abort', abort, { once: true });
    change();
  });
}

async function connect(feed) {
  const { path, token, offline, paused } = feed.spec;
  if (feed.closed || offline || paused || feed.pc || feed.retry || !path || !token) return;
  if (!feed.imageUrl) state(feed, waitingState(feed));
  const pc = new RTCPeerConnection();
  const cancel = new AbortController();
  const timeout = setTimeout(() => cancel.abort(), 7000);
  feed.pc = pc;
  feed.cancel = cancel;
  feed.lastFrame = performance.now();
  let awaitingPublisher = false;
  try {
    feed.receiver = pc.addTransceiver('video', { direction: 'recvonly' }).receiver;
    updateReceiverDelay(feed);
    pc.addEventListener('track', event => {
      if (feed.pc !== pc) return;
      feed.video.srcObject = new MediaStream([event.track]);
      void feed.video.play().catch(() => {});
    });
    pc.addEventListener('connectionstatechange', () => {
      if (feed.pc !== pc) return;
      if (pc.connectionState === 'failed') retry(feed);
      if (pc.connectionState === 'disconnected') setTimeout(() => {
        if (feed.pc === pc && pc.connectionState === 'disconnected') retry(feed);
      }, 1800);
    });
    await pc.setLocalDescription(await pc.createOffer());
    await waitForIce(pc, cancel.signal);
    const response = await fetch('/media/' + encodeURIComponent(path) + '/whep', {
      method: 'POST',
      headers: { 'Content-Type': 'application/sdp', Authorization: 'Bearer ' + token },
      body: pc.localDescription.sdp,
      signal: cancel.signal
    });
    if (response.status !== 201) {
      awaitingPublisher = response.status === 404;
      throw new Error('WHEP ' + response.status);
    }
    const session = new URL(response.headers.get('Location') ?? '/', location.origin);
    if (session.origin !== location.origin ||
        !session.pathname.startsWith('/media/' + path + '/whep/'))
      throw new Error('Invalid media session address');
    const mediaSession = { url: session.href, token };
    if (feed.pc !== pc) {
      closeMediaSession(mediaSession);
      return;
    }
    feed.session = mediaSession;
    await pc.setRemoteDescription({ type: 'answer', sdp: await response.text() });
  } catch (error) {
    if (!feed.closed && feed.pc === pc) {
      feed.node.dataset.error = error.message;
      retry(feed, awaitingPublisher && isStationViewer(feed) ? 400 : 1300);
    }
  } finally {
    clearTimeout(timeout);
  }
}

function retry(feed, delay = 1300) {
  disposeConnection(feed);
  if (feed.state === 'live') {
    feed.waitingSince = performance.now() - (isStationViewer(feed) || presentation ? 650 : 0);
    feed.nextFallbackPoll = 0;
  }
  if (!feed.imageUrl) state(feed, waitingState(feed));
  if (!feed.retry && !feed.closed) feed.retry = setTimeout(() => {
    feed.retry = null;
    void connect(feed);
  }, delay);
}

function presentationFrame(feed) {
  if (!presentation || performance.now() < feed.nextFrameReport) return;
  feed.nextFrameReport = performance.now() + 1000;
  post({ kind: 'frame', id: feed.spec.id, state: feed.state });
}

function reportFrame(feed) {
  if (feed.closed) return;
  feed.video.requestVideoFrameCallback?.(() => reportFrame(feed));
  if (feed.pc && feed.video.srcObject && feed.video.videoWidth && feed.video.videoHeight) {
    feed.lastFrame = performance.now();
    feed.hadImage = true;
    rememberFrame(feed, feed.video, feed.video.videoWidth, feed.video.videoHeight);
    clearFallback(feed);
    if (feed.state !== 'live') {
      state(feed, 'live');
      sizeVideo(feed);
    }
    presentationFrame(feed);
  }
}

function clearFallback(feed) {
  feed.fallbackAbort?.abort();
  if (!feed.imageUrl) return;
  URL.revokeObjectURL(feed.imageUrl);
  feed.imageUrl = null;
  feed.fallbackVersion = null;
  feed.image.hidden = true;
  feed.image.removeAttribute('src');
}

async function pollFallback(feed) {
  const now = performance.now();
  const focusedStation = isStationViewer(feed);
  if (feed.state === 'fallback' && now - feed.fallbackAt > 2200) {
    clearFallback(feed);
    state(feed, waitingState(feed));
  }
  if (feed.closed || feed.spec.offline || feed.spec.paused || !(feed.spec.path === 'teacher' || feed.spec.path.startsWith('desk-')) || feed.state === 'live' ||
      feed.pollingFallback || now - feed.waitingSince < (focusedStation || presentation ? 650 : 3900) || now < feed.nextFallbackPoll) return;
  feed.pollingFallback = true;
  feed.nextFallbackPoll = now + (focusedStation ? 25 : 500);
  const path = feed.spec.path;
  const controller = new AbortController();
  feed.fallbackAbort = controller;
  let rearm = false;
  try {
    const headers = { Authorization: 'Bearer ' + feed.spec.token };
    if (feed.fallbackVersion) headers['If-None-Match'] = feed.fallbackVersion;
    const response = await fetch('/api/media/fallback/' + encodeURIComponent(path) + (focusedStation ? '?next=1' : ''), {
      headers,
      cache: 'no-store',
      signal: AbortSignal.any([controller.signal, AbortSignal.timeout(focusedStation ? 700 : 1800)])
    });
    if (response.status === 404) feed.nextFallbackPoll = performance.now() + 6000;
    rearm = focusedStation && [200, 204, 304].includes(response.status);
    if (response.status !== 200 || response.headers.get('Content-Type') !== 'image/jpeg') return;
    const frame = await response.blob();
    if (controller.signal.aborted || feed.closed || feed.node.hidden || feed.spec.offline || feed.spec.paused ||
        feed.spec.path !== path || feed.state === 'live') return;
    const previous = feed.imageUrl;
    feed.imageUrl = URL.createObjectURL(frame);
    feed.fallbackVersion = response.headers.get('ETag');
    feed.image.src = feed.imageUrl;
    feed.fallbackAt = performance.now();
    if (previous) URL.revokeObjectURL(previous);
  } catch (_) {
    if (!controller.signal.aborted) feed.nextFallbackPoll = performance.now() + (focusedStation ? 250 : 1200);
  } finally {
    if (feed.fallbackAbort === controller) feed.fallbackAbort = null;
    feed.pollingFallback = false;
    if (rearm && !controller.signal.aborted && !feed.closed && !feed.node.hidden && !document.hidden && feed.state !== 'live')
      setTimeout(() => void pollFallback(feed), Math.max(10, Math.ceil(feed.nextFallbackPoll - performance.now())));
  }
}

function sizeVideo(feed) {
  const { video, image } = feed;
  const usingFallback = feed.state === 'fallback';
  const actual = !usingFallback && document.documentElement.classList.contains('actual') && video.videoWidth > 0;
  video.style.width = actual ? (video.videoWidth / window.devicePixelRatio) + 'px' : '';
  video.style.height = actual ? (video.videoHeight / window.devicePixelRatio) + 'px' : '';
  const width = usingFallback ? image.naturalWidth : feed.state === 'live' ? video.videoWidth : 0;
  const height = usingFallback ? image.naturalHeight : feed.state === 'live' ? video.videoHeight : 0;
  if (!width) feed.reportedSize = '';
  const size = width + 'x' + height;
  if (feed.spec.focus && width > 0 && feed.reportedSize !== size) {
    feed.reportedSize = size;
    post({ kind: 'resolution', id: feed.spec.id, width, height });
  }
  drawCursor(feed);
}

function imageBounds(feed) {
  const source = feed.state === 'fallback' ? feed.image : feed.video;
  const width = source.naturalWidth ?? source.videoWidth;
  const height = source.naturalHeight ?? source.videoHeight;
  const rect = source.getBoundingClientRect();
  if (!width || !height || !rect.width || !rect.height) return null;
  const scale = Math.min(rect.width / width, rect.height / height);
  return { left: rect.left + (rect.width - width * scale) / 2,
    top: rect.top + (rect.height - height * scale) / 2, width: width * scale, height: height * scale };
}

function drawCursor(feed) {
  let local = false;
  let position = null;
  if (feed.spec.focus && feed.spec.separateCursor && !feed.node.hidden &&
      ['live', 'fallback'].includes(feed.state)) {
    const bounds = imageBounds(feed);
    if (bounds) {
      local = feed.spec.control && feed.cursorPoint != null;
      position = local ? feed.cursorPoint : feed.remoteCursor?.visible ? {
        x: bounds.left + bounds.width * feed.remoteCursor.x,
        y: bounds.top + bounds.height * feed.remoteCursor.y,
      } : null;
      if (position && (position.x < 0 || position.y < 0 ||
          position.x >= document.documentElement.clientWidth || position.y >= document.documentElement.clientHeight ||
          position.x < bounds.left || position.x > bounds.left + bounds.width ||
          position.y < bounds.top || position.y > bounds.top + bounds.height)) position = null;
    }
  }
  feed.video.classList.toggle('draw-local-cursor', local && Boolean(position));
  feed.cursor.hidden = !position;
  if (!position) return;
  feed.cursor.style.translate = position.x + 'px ' + position.y + 'px';
  feed.cursor.dataset.shape = feed.remoteCursor?.shape ?? 'arrow';
  feed.cursor.dataset.source = local ? 'local' : 'remote';
}

async function pollCursor(feed) {
  if (feed.pollingCursor || feed.closed || !feed.spec.focus || !feed.spec.separateCursor ||
      !['live', 'fallback'].includes(feed.state) || !feed.spec.path || !feed.spec.token) return;
  const path = feed.spec.path;
  feed.pollingCursor = true;
  try {
    const result = await fetch('/api/media/cursor/' + encodeURIComponent(path), {
      headers: { Authorization: 'Bearer ' + feed.spec.token },
      cache: 'no-store',
      signal: AbortSignal.timeout(450)
    });
    const cursor = result.status === 200 ? await result.json() : null;
    if (!feed.closed && feed.spec.separateCursor && feed.spec.path === path) feed.remoteCursor = cursor;
  } catch (_) {
    feed.remoteCursor = null;
  } finally {
    feed.pollingCursor = false;
    if (!feed.closed) drawCursor(feed);
  }
}

function updateReceiverDelay(feed) {
  if (isStationViewer(feed) && feed.receiver && 'jitterBufferTarget' in feed.receiver) {
    feed.receiver.jitterBufferTarget = feed.spec.control ? 0 : 35;
  }
}

async function reportStats(feed) {
  const pc = feed.pc;
  if (!pc || feed.state !== 'live' || feed.readingStats) return;
  feed.readingStats = true;
  try {
    const report = await pc.getStats();
    if (feed.pc !== pc || feed.state !== 'live') return;
    const entries = Array.from(report.values());
    const video = entries.find(item => item.type === 'inbound-rtp' && item.kind === 'video');
    if (!video) return;
    const pair = report.get(report.get(video.transportId)?.selectedCandidatePairId);
    const transport = report.get(pair?.localCandidateId)?.protocol;
    const previous = feed.stats;
    feed.stats = video;
    const sameSample = previous?.id === video.id && previous.timestamp < video.timestamp;
    const fps = sameSample
      ? Math.max(0, Math.round((video.framesDecoded - previous.framesDecoded) * 1000 / (video.timestamp - previous.timestamp)))
      : video.framesPerSecond;
    const emitted = sameSample ? video.jitterBufferEmittedCount - previous.jitterBufferEmittedCount : 0;
    const bufferMs = emitted > 0 ? (video.jitterBufferDelay - previous.jitterBufferDelay) * 1000 / emitted : null;
    post({ kind: 'stats', id: feed.spec.id, transport, fps: Number.isFinite(fps) ? fps : null,
      roundTripMs: Number.isFinite(pair?.currentRoundTripTime) ? Math.round(pair.currentRoundTripTime * 1000) : null,
      bufferMs: Number.isFinite(bufferMs) && bufferMs >= 0 ? Math.round(bufferMs) : null });
  } catch (_) {
    // A peer can close while WebView is collecting statistics.
  } finally {
    feed.readingStats = false;
  }
}

function create(spec) {
  const node = document.createElement('article');
  node.className = 'tile';
  const body = document.createElement('div');
  body.className = 'body';
  const video = document.createElement('video');
  video.muted = true;
  video.autoplay = true;
  video.playsInline = true;
  video.tabIndex = 0;
  const image = document.createElement('img');
  image.className = 'fallback-image';
  image.alt = '';
  image.hidden = true;
  const snapshot = spec.focus && !presentation ? null : document.createElement('canvas');
  const snapshotLabel = snapshot && document.createElement('span');
  if (snapshot) {
    snapshot.width = snapshot.height = 0;
    snapshot.className = 'snapshot';
    snapshot.hidden = true;
    snapshot.setAttribute('aria-hidden', 'true');
    snapshotLabel.className = 'snapshot-label';
    snapshotLabel.textContent = 'ภาพล่าสุด';
    snapshotLabel.hidden = true;
  }
  const cursor = document.createElement('span');
  cursor.className = 'screen-cursor';
  cursor.setAttribute('aria-hidden', 'true');
  cursor.hidden = true;
  document.body.append(cursor);
  const badge = document.createElement('span');
  badge.className = 'state';
  const badgeIcon = playerIcon('clock-circle');
  const badgeTitle = document.createElement('strong');
  const badgeDetail = document.createElement('small');
  badge.append(badgeIcon, badgeTitle, badgeDetail);
  const liveDot = document.createElement('span');
  liveDot.className = 'live-dot';
  liveDot.setAttribute('role', 'img');
  liveDot.setAttribute('aria-label', 'กำลังแสดงภาพสด');
  liveDot.title = 'กำลังแสดงภาพสด';
  liveDot.hidden = true;
  const label = document.createElement('div');
  label.className = 'label';
  const caption = document.createElement('div');
  caption.className = 'caption';
  const identity = document.createElement('div');
  identity.className = 'identity';
  const text = document.createElement('div');
  text.className = 'tile-text';
  text.append(caption, identity);
  const more = document.createElement('button');
  more.type = 'button';
  more.className = 'tile-options';
  more.append(playerIcon('menu-dots'));
  label.append(text, more);
  body.append(video, image);
  if (snapshot) body.append(snapshot, snapshotLabel);
  body.append(badge, liveDot);
  node.append(body, label);
  const feed = { spec, node, video, image, snapshot, snapshotLabel, cursor, badge, badgeIcon, badgeTitle, badgeDetail, liveDot,
    caption, identity, more, lastFrame: 0, hadImage: false, waitingSince: performance.now(), nextFallbackPoll: 0,
    nextStats: 0, nextSnapshot: 0, nextFrameReport: 0 };
  image.addEventListener('load', () => {
    if (!feed.imageUrl || image.src !== feed.imageUrl || feed.spec.paused) return;
    rememberFrame(feed, image, image.naturalWidth, image.naturalHeight);
    feed.fallbackAt = performance.now();
    feed.hadImage = true;
    image.hidden = false;
    state(feed, 'fallback');
    presentationFrame(feed);
    sizeVideo(feed);
  });
  more.addEventListener('click', event => {
    event.stopPropagation();
    const rect = more.getBoundingClientRect();
    openTileMenu(feed, rect.right - 160, rect.bottom + 4);
  });
  node.addEventListener('click', () => {
    if (feed.spec.focus) return;
    post({ kind: 'select', id: feed.spec.id });
  });
  node.addEventListener('contextmenu', event => {
    if (feed.spec.focus) return;
    event.preventDefault();
    openTileMenu(feed, event.clientX, event.clientY);
  });
  if (video.requestVideoFrameCallback) video.requestVideoFrameCallback(() => reportFrame(feed));
  else video.addEventListener('timeupdate', () => reportFrame(feed));
  video.addEventListener('resize', () => sizeVideo(feed));
  function point(event) {
    if (!feed.spec.control || !['live', 'fallback'].includes(feed.state)) return null;
    const bounds = imageBounds(feed);
    if (!bounds) return null;
    const x = (event.clientX - bounds.left) / bounds.width;
    const y = (event.clientY - bounds.top) / bounds.height;
    return x >= 0 && x <= 1 && y >= 0 && y <= 1 ? { x, y } : null;
  }
  function sendInput(input) {
    post({ kind: 'input', id: feed.spec.id, input });
  }
  function pointer(event, kind) {
    const position = point(event);
    if (!position) return;
    event.preventDefault();
    video.focus();
    sendInput({ kind, ...position });
  }
  let dragStart = null;
  let dragged = false;
  let moveTimer = 0;
  let lastMove = null;
  let nextMoveAt = 0;
  function stopMove() {
    clearTimeout(moveTimer);
    moveTimer = 0;
    lastMove = null;
    nextMoveAt = 0;
  }
  function flushMove() {
    moveTimer = 0;
    const position = lastMove;
    lastMove = null;
    if (position && !feed.closed && feed.spec.control && feed.spec.separateCursor &&
        ['live', 'fallback'].includes(feed.state)) {
      nextMoveAt = performance.now() + 16;
      sendInput({ kind: 'move', ...position });
    }
  }
  video.addEventListener('pointermove', event => {
    const position = feed.spec.separateCursor ? point(event) : null;
    feed.cursorPoint = position ? { x: event.clientX, y: event.clientY } : null;
    drawCursor(feed);
    if (!position || event.buttons !== 0) return;
    lastMove = position;
    if (moveTimer) return;
    const wait = nextMoveAt - performance.now();
    if (wait > 0) moveTimer = setTimeout(flushMove, wait);
    else flushMove();
  });
  video.addEventListener('pointerleave', () => {
    stopMove();
    feed.cursorPoint = null;
    drawCursor(feed);
  });
  video.addEventListener('pointerdown', event => {
    stopMove();
    dragged = false;
    dragStart = feed.spec.extendedInput && event.button === 0 ? point(event) : null;
    if (dragStart) dragStart = { position: dragStart, x: event.clientX, y: event.clientY };
  });
  video.addEventListener('pointercancel', () => { dragStart = null; stopMove(); });
  video.addEventListener('pointerup', event => {
    const start = dragStart;
    dragStart = null;
    if (!start || Math.hypot(event.clientX - start.x, event.clientY - start.y) < 6) return;
    const end = point(event);
    if (!end) return;
    dragged = true;
    sendInput({ kind: 'drag', ...start.position, endX: end.x, endY: end.y });
  });
  video.addEventListener('click', event => { if (!dragged) pointer(event, 'click'); });
  node.addEventListener('dblclick', event => {
    if (event.target.closest('button')) return;
    if (!feed.spec.focus) post({ kind: 'open', id: feed.spec.id });
  });
  video.addEventListener('contextmenu', event => {
    event.preventDefault();
    pointer(event, 'right');
  });
  video.addEventListener('wheel', event => {
    const position = feed.spec.extendedInput && !event.shiftKey ? point(event) : null;
    if (!position || event.deltaY === 0) return;
    event.preventDefault();
    const wheel = -Math.sign(event.deltaY);
    sendInput({ kind: 'wheel', ...position, wheel });
  }, { passive: false });
  video.addEventListener('keydown', event => {
    if (feed.spec.control && ['live', 'fallback'].includes(feed.state) &&
        event.ctrlKey && !event.shiftKey && !event.altKey && !event.metaKey && event.code === 'KeyV') {
      event.preventDefault();
      if (!event.repeat) post({ kind: 'paste', id: feed.spec.id });
      return;
    }
    if (!feed.spec.focus && (event.key === 'Enter' || event.key === ' ')) {
      event.preventDefault();
      if (!event.repeat) post({ kind: event.key === 'Enter' ? 'open' : 'select', id: feed.spec.id });
      return;
    }
    if (!feed.spec.focus && (event.key === 'ContextMenu' || event.shiftKey && event.key === 'F10')) {
      event.preventDefault();
      const rect = video.getBoundingClientRect();
      openTileMenu(feed, rect.left + 12, rect.top + 12);
      return;
    }
    const key = event.keyCode;
    if (feed.spec.control && ['live', 'fallback'].includes(feed.state) && !event.repeat &&
        !event.ctrlKey && !event.altKey && !event.metaKey &&
        key >= 8 && key <= 90 && ![16, 17, 18, 20, 27].includes(key)) {
      event.preventDefault();
      sendInput({ kind: 'key', key });
    }
  });
  return feed;
}

function playerIcon(name) {
  const namespace = 'http://www.w3.org/2000/svg';
  const svg = document.createElementNS(namespace, 'svg');
  const use = document.createElementNS(namespace, 'use');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  use.setAttribute('href', 'player-menu-icons.svg#' + name);
  svg.append(use);
  return svg;
}

function update(specs, expanded = false, actualPixels = false) {
  document.documentElement.classList.toggle('expanded', expanded);
  document.documentElement.classList.toggle('actual', expanded && actualPixels);
  const wanted = new Set(specs.map(spec => spec.id));
  for (const [id, feed] of feeds) {
    if (wanted.has(id)) continue;
    if (menuFeed === feed) closeTileMenu();
    feed.closed = true;
    clearTimeout(feed.retry);
    disposeConnection(feed);
    clearFallback(feed);
    feed.node.remove();
    feed.cursor.remove();
    feeds.delete(id);
  }
  for (const spec of specs) {
    let feed = feeds.get(spec.id);
    if (!feed) feed = create(spec);
    feeds.set(spec.id, feed);
    const captureChanged = Boolean(feed.spec.nativeCapture) !== Boolean(spec.nativeCapture);
    const controlChanged = Boolean(feed.spec.control) !== Boolean(spec.control);
    const resumed = feed.spec.paused && !spec.paused;
    if (spec.offline || spec.paused) {
      if (!spec.offline && !feed.spec.paused && feed.state === 'live' && feed.video.readyState >= 2) {
        feed.nextSnapshot = 0;
        rememberFrame(feed, feed.video, feed.video.videoWidth, feed.video.videoHeight);
      }
      clearTimeout(feed.retry);
      feed.retry = null;
      if (feed.pc) disposeConnection(feed);
      clearFallback(feed);
    }
    if (feed.snapshot && (spec.offline || spec.desktopUnavailable || spec.snapshotKey !== feed.spec.snapshotKey)) {
      feed.snapshot.width = feed.snapshot.height = 0;
      feed.nextSnapshot = 0;
      feed.hadImage = false;
    }
    feed.spec = spec;
    if (!spec.separateCursor || controlChanged) feed.cursorPoint = null;
    if (!spec.separateCursor) feed.remoteCursor = null;
    if (controlChanged) updateReceiverDelay(feed);
    feed.caption.textContent = spec.label + (spec.control ? ' · กำลังควบคุม' : '');
    feed.caption.title = feed.caption.textContent;
    feed.identity.textContent = spec.identityLabel ?? '—';
    feed.identity.title = feed.identity.textContent;
    feed.more.setAttribute('aria-label', 'เมนูเครื่อง ' + spec.label);
    feed.node.title = spec.address ? 'IP ' + spec.address : '';
    feed.video.setAttribute('aria-label', spec.label);
    const parent = spec.focus ? focus : grid;
    if (feed.node.parentNode !== parent) parent.append(feed.node);
    if (expanded) sizeVideo(feed);
    if (spec.offline) {
      feed.hadImage = false;
      feed.waitingSince = performance.now();
      state(feed, 'offline');
    } else if (spec.paused) {
      state(feed, spec.imagesHidden ? 'disabled' : spec.desktopUnavailable ? 'protected' : waitingState(feed));
    } else {
      if (resumed) {
        feed.waitingSince = performance.now();
        feed.nextFallbackPoll = 0;
      }
      if (!['live', 'fallback'].includes(feed.state)) state(feed, waitingState(feed));
      if (captureChanged) retry(feed);
      else void connect(feed);
    }
    drawCursor(feed);
  }
  focus.hidden = focus.childElementCount === 0;
  applyVisibility();
}

function applyVisibility() {
  if (visibleDesks !== null) {
    let next = grid.firstElementChild;
    for (const id of visibleDesks) {
      const tile = feeds.get(id)?.node;
      if (!tile || tile.parentNode !== grid) continue;
      if (tile === next) next = next.nextElementSibling;
      else if (typeof grid.moveBefore === 'function') grid.moveBefore(tile, next);
      else grid.insertBefore(tile, next);
    }
  }
  let any = false;
  for (const feed of feeds.values()) {
    const hidden = !feed.spec.focus && visibleDesks !== null && !visibleDesks.has(feed.spec.id);
    if (feed.node.hidden && !hidden) feed.lastFrame = performance.now();
    feed.node.hidden = hidden;
    feed.node.classList.toggle('selected', !feed.spec.focus && feed.spec.id === selectedDesk);
    if (hidden && menuFeed === feed) closeTileMenu();
    any ||= !feed.node.hidden;
  }
  empty.hidden = any;
  const expanded = document.documentElement.classList.contains('expanded');
  const hasFilter = visibleDesks !== null && feeds.size > 0;
  emptyTitle.textContent = expanded ? viewerStatus?.title ?? 'กำลังรอภาพสด' :
    hasFilter ? 'ไม่พบเครื่องที่ตรงกับตัวกรอง' : 'ยังไม่มีเครื่องที่จับคู่';
  emptyHint.textContent = expanded ? viewerStatus?.detail ?? 'กำลังเปิดการเชื่อมต่อภาพ' :
    'เครื่องที่จับคู่แล้วจะแสดงที่นี่ แม้ขณะออฟไลน์';
  emptyHint.hidden = !expanded && hasFilter;
  empty.dataset.tone = expanded ? viewerStatus?.tone ?? 'waiting' : '';
}

window.addEventListener('resize', () => {
  closeTileMenu();
  if (document.documentElement.classList.contains('expanded'))
    for (const feed of feeds.values()) sizeVideo(feed);
});
window.addEventListener('keydown', event => {
  if (!document.documentElement.classList.contains('expanded') || !['F11', 'Escape'].includes(event.key)) return;
  event.preventDefault();
  if (!event.repeat) post({ kind: 'shortcut', state: event.key });
});
setInterval(() => {
  if (document.hidden) return;
  for (const feed of feeds.values()) {
    if (feed.node.hidden || feed.spec.paused) continue;
    const now = performance.now();
    const focusedStation = isStationViewer(feed);
    const frameTimeout = (focusedStation || presentation) && feed.state === 'live' ? 1800 : 8000;
    if (feed.pc && now - feed.lastFrame > frameTimeout) retry(feed);
    void pollFallback(feed);
    if (focusedStation) void pollCursor(feed);
    if (focusedStation && now >= feed.nextStats) {
      feed.nextStats = now + 2000;
      void reportStats(feed);
    }
  }
}, 125);
document.addEventListener('visibilitychange', () => {
  if (!document.hidden) for (const feed of feeds.values()) feed.lastFrame = performance.now();
});
window.chrome?.webview?.addEventListener('message', event => {
  if (event.data?.kind === 'feeds') update(event.data.feeds, event.data.expanded, event.data.actualPixels);
  if (event.data?.kind === 'viewer-status') {
    viewerStatus = event.data;
    for (const feed of feeds.values()) if (feed.spec.focus && feed.state && !['live', 'fallback'].includes(feed.state)) state(feed, feed.state);
    applyVisibility();
  }
  if (event.data?.kind === 'filter') {
    visibleDesks = event.data.visible ? new Set(event.data.visible) : null;
    selectedDesk = event.data.selected ?? null;
    if (Number.isFinite(event.data.tileSize)) {
      const size = Math.max(144, Math.min(352, Math.round(event.data.tileSize)));
      grid.style.setProperty('--tile-size', size + 'px');
    }
    applyVisibility();
  }
});
// Allows the same player to be exercised in an ordinary browser in a local test.
window.classroomFeeds = update;
post({ kind: 'ready' });
