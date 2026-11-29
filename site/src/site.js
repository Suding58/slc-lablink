import { createHeroParticles } from './hero-particles.js';

const motion = window.matchMedia('(prefers-reduced-motion: reduce)');

const header = document.querySelector('.site-header');
if (header && 'ResizeObserver' in window) {
  const updateHeaderSpace = () =>
    document.documentElement.style.setProperty('--site-header-height', `${header.offsetHeight}px`);
  updateHeaderSpace();
  new ResizeObserver(updateHeaderSpace).observe(header);
}

const heroParticles = document.querySelector('[data-hero-particles]');
if (heroParticles) createHeroParticles(heroParticles, motion);

const revealed = document.querySelectorAll('[data-reveal]');
if (revealed.length && 'IntersectionObserver' in window && !motion.matches) {
  const observer = new IntersectionObserver((entries) => {
    for (const entry of entries) {
      if (!entry.isIntersecting) continue;
      entry.target.classList.add('is-visible');
      observer.unobserve(entry.target);
    }
  }, { threshold: 0.09 });
  for (const section of revealed) {
    section.classList.add('reveal-ready');
    observer.observe(section);
  }
}

const tour = document.querySelector('[data-tour]');
if (tour) {
  const tabs = [...tour.querySelectorAll('[role="tab"]')];
  const panel = tour.querySelector('[role="tabpanel"]');
  const photo = tour.querySelector('#tour-image');
  const figure = photo.closest('a');
  const caption = tour.querySelector('#tour-caption');
  const guide = tour.querySelector('#tour-guide');

  function select(tab) {
    for (const item of tabs) {
      item.setAttribute('aria-selected', String(item === tab));
      item.tabIndex = item === tab ? 0 : -1;
    }
    const title = tab.querySelector('strong').textContent;
    const source = `/assets/${tab.dataset.image}.png`;
    panel.setAttribute('aria-labelledby', tab.id);
    photo.src = source;
    photo.alt = `หน้า${title}ของ SLC LabLink`;
    figure.href = source;
    caption.textContent = tab.dataset.caption;
    guide.href = `/guide/#${tab.dataset.target}`;
    if (!motion.matches) {
      photo.getAnimations().forEach((animation) => animation.cancel());
      photo.animate([{ opacity: 0.65 }, { opacity: 1 }], { duration: 230, easing: 'ease-out' });
    }
  }

  for (const [index, tab] of tabs.entries()) {
    tab.tabIndex = index === 0 ? 0 : -1;
    tab.addEventListener('click', () => select(tab));
    tab.addEventListener('keydown', (event) => {
      let next;
      switch (event.key) {
        case 'ArrowUp':
        case 'ArrowLeft': next = (index + tabs.length - 1) % tabs.length; break;
        case 'ArrowDown':
        case 'ArrowRight': next = (index + 1) % tabs.length; break;
        case 'Home': next = 0; break;
        case 'End': next = tabs.length - 1; break;
        default: return;
      }
      event.preventDefault();
      select(tabs[next]);
      tabs[next].focus();
    });
  }
}

const sidebar = document.querySelector('[data-guide-sidebar]');
if (sidebar) {
  const search = sidebar.querySelector('[data-guide-search]');
  const query = search.querySelector('input');
  const status = search.querySelector('[role="status"]');
  const empty = document.querySelector('[data-guide-empty]');
  const toggle = sidebar.querySelector('[data-toc-toggle]');
  const topic = toggle.querySelector('[data-active-topic]');
  const nav = sidebar.querySelector('.toc-links');
  const normalize = text => text.normalize().toLocaleLowerCase('th');
  const entries = [...nav.querySelectorAll('a[href^="#"]')].map((link) => {
    const section = document.getElementById(link.hash.slice(1));
    section.tabIndex = -1;
    return { section, link, text: normalize(section.textContent) };
  });

  let current;
  let frame = 0;
  function showCurrent(entry) {
    if (current === entry) return;
    current?.link.removeAttribute('aria-current');
    current = entry;
    topic.textContent = current?.link.textContent ?? '';
    if (!current) return;
    current.link.setAttribute('aria-current', 'location');
    keepCurrentInView();
  }

  function keepCurrentInView() {
    if (!current || !nav.clientHeight) return;
    const item = current.link.getBoundingClientRect();
    const area = nav.getBoundingClientRect();
    if (item.top < area.top) nav.scrollTop += item.top - area.top;
    else if (item.bottom > area.bottom) nav.scrollTop += item.bottom - area.bottom;
  }

  function checkReadingPosition() {
    frame = 0;
    const visible = entries.filter(({ section }) => !section.hidden);
    const top = (header?.offsetHeight ?? 0) + toggle.offsetHeight + 28;
    const bottom = window.scrollY + window.innerHeight >= document.documentElement.scrollHeight - 2;
    const atHeading = visible.findLast(({ section }) => section.getBoundingClientRect().top <= top);
    showCurrent((bottom && atHeading ? visible.at(-1) : atHeading) ?? visible[0]);
  }

  function scheduleReadingCheck() {
    if (!frame) frame = requestAnimationFrame(checkReadingPosition);
  }

  function closeToc() {
    const wasOpen = toggle.getAttribute('aria-expanded') === 'true';
    toggle.setAttribute('aria-expanded', 'false');
    return wasOpen;
  }

  function filter() {
    const terms = normalize(query.value).trim().split(/\s+/).filter(Boolean);
    let visible = 0;
    for (const entry of entries) {
      const match = terms.every(term => entry.text.includes(term));
      entry.section.hidden = !match;
      entry.link.hidden = !match;
      visible += Number(match);
    }
    empty.hidden = visible !== 0;
    status.textContent = terms.length ? `พบ ${visible} จาก ${entries.length} หัวข้อ` : '';
    checkReadingPosition();
  }

  document.documentElement.classList.add('guide-navigation');
  sidebar.dataset.enhanced = '';
  toggle.hidden = false;
  search.hidden = false;
  toggle.addEventListener('click', () => {
    if (closeToc()) return;
    toggle.setAttribute('aria-expanded', 'true');
    keepCurrentInView();
  });
  nav.addEventListener('click', (event) => {
    const link = event.target.closest('a');
    if (link && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey) closeToc();
  });
  document.addEventListener('click', (event) => {
    if (!sidebar.contains(event.target)) closeToc();
  });
  sidebar.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && closeToc()) toggle.focus();
  });

  query.addEventListener('input', filter);
  window.addEventListener('scroll', scheduleReadingCheck, { passive: true });
  window.addEventListener('resize', scheduleReadingCheck);
  window.addEventListener('hashchange', () => {
    const selected = entries.find(entry => entry.link.hash === location.hash);
    if (!selected) return;
    if (selected.section.hidden) {
      query.value = '';
      filter();
      selected.section.scrollIntoView();
    }
    showCurrent(selected);
    scheduleReadingCheck();
  });
  showCurrent(entries.find(entry => entry.link.hash === location.hash) ?? entries[0]);
  window.addEventListener('load', scheduleReadingCheck, { once: true });
}

const releaseLinks = document.querySelector('[data-release-links]');
if (releaseLinks) {
  const installer = releaseLinks.querySelector('[data-installer-link]');
  const downloadStatus = releaseLinks.querySelector('[data-download-status]');
  const sourceLink = releaseLinks.querySelector('[data-source-link]');
  const sourceStatus = releaseLinks.querySelector('[data-source-status]');
  const repo = import.meta.env.VITE_GITHUB_REPOSITORY?.trim().replace(/\/$/, '');

  if (repo && /^https:\/\/github\.com\/[A-Za-z\d-]+\/[A-Za-z\d][A-Za-z\d_.-]*$/i.test(repo)) {
    const releases = new URL(`${repo}/releases`);
    let file;
    try {
      file = new URL(import.meta.env.VITE_GITHUB_RELEASE_URL);
    } catch {
      // Without a direct asset URL, use the repository's releases page.
    }
    const isReleaseFile = file?.origin === releases.origin && file.pathname.startsWith(`${releases.pathname}/download/`);
    sourceLink.href = repo;
    sourceLink.querySelector('span').textContent = 'ดูซอร์สโค้ดบน GitHub';
    sourceStatus.hidden = true;
    installer.href = isReleaseFile ? file.href : releases.href;
    installer.textContent = isReleaseFile ? 'ดาวน์โหลด v1.0.0' : 'ดูรุ่นใน GitHub Releases';
    downloadStatus.hidden = true;
    installer.hidden = false;
  }

  if (import.meta.env.DEV) {
    const local = '/downloads/slc-lablink-setup-1.0.0.exe';
    fetch(local, { method: 'HEAD' }).then((response) => {
      if (!response.ok || !response.headers.has('content-disposition')) return;
      installer.href = local;
      installer.download = 'SLC LabLink Setup 1.0.0.exe';
      installer.textContent = 'ดาวน์โหลด v1.0.0';
      installer.hidden = false;
      downloadStatus.hidden = false;
      const bytes = Number(response.headers.get('content-length'));
      const size = bytes > 0 ? ` · ${(bytes / (1024 * 1024)).toLocaleString('th-TH', { maximumFractionDigits: 1 })} MiB` : '';
      downloadStatus.textContent = `ไฟล์ตัวติดตั้งสำหรับทดสอบบนเครื่องนี้${size}`;
    }).catch(() => {});
  }
}

const pictureLinks = document.querySelectorAll('a[data-zoom], .guide-content figure > a');
if (pictureLinks.length && typeof HTMLDialogElement.prototype.showModal === 'function') {
  const dialog = document.createElement('dialog');
  dialog.className = 'image-dialog';
  dialog.setAttribute('aria-label', 'ภาพประกอบขนาดเต็ม');
  dialog.innerHTML = '<figure><img alt=""><figcaption><span></span><button type="button">ปิดภาพ</button></figcaption></figure>';
  const zoomed = dialog.querySelector('img');
  const label = dialog.querySelector('figcaption span');
  const close = dialog.querySelector('button');
  let trigger;
  close.addEventListener('click', () => dialog.close());
  dialog.addEventListener('click', (event) => {
    if (event.target === dialog) dialog.close();
  });
  dialog.addEventListener('close', () => {
    trigger?.focus({ preventScroll: true });
    trigger = undefined;
  });
  document.body.append(dialog);
  for (const link of pictureLinks) {
    link.setAttribute('aria-haspopup', 'dialog');
    link.addEventListener('click', (event) => {
      if (event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
      event.preventDefault();
      trigger = link;
      const thumbnail = link.querySelector('img');
      zoomed.alt = thumbnail.alt;
      zoomed.src = link.href;
      label.textContent = thumbnail.alt;
      dialog.showModal();
      close.focus();
    });
  }
}
