export function createHeroParticles(canvas, motion) {
  const context = canvas.getContext('2d');
  if (!context) return;

  const colors = ['#a3c4ff', '#dce8ff', '#95e9d5'];
  const particles = [];
  let width = 0;
  let height = 0;
  let request = 0;
  let lastPaint = 0;
  let visible = !('IntersectionObserver' in window);

  function draw(time, seconds = 0) {
    context.clearRect(0, 0, width, height);
    for (const point of particles) {
      point.x = (point.x + point.dx * seconds / width + 1) % 1;
      point.y = (point.y - point.speed * seconds / height + 1) % 1;
      const x = point.x * width;
      const y = point.y * height;
      const alpha = point.alpha * (0.9 + 0.1 * Math.sin(time * 0.001 + point.phase));
      context.fillStyle = point.color;
      if (point.radius > 1.25) {
        context.globalAlpha = alpha * 0.17;
        context.beginPath();
        context.arc(x, y, point.radius * 2.8, 0, Math.PI * 2);
        context.fill();
      }
      context.globalAlpha = alpha;
      context.beginPath();
      context.arc(x, y, point.radius, 0, Math.PI * 2);
      context.fill();
    }
    context.globalAlpha = 1;
  }

  function tick(time) {
    if (!lastPaint || time - lastPaint >= 32) {
      draw(time, lastPaint ? Math.min((time - lastPaint) / 1000, 0.07) : 0);
      lastPaint = time;
    }
    request = requestAnimationFrame(tick);
  }

  function refresh() {
    if (visible && !document.hidden && !motion.matches && width > 0 && height > 0) {
      if (!request) request = requestAnimationFrame(tick);
      return;
    }
    if (request) cancelAnimationFrame(request);
    request = 0;
    lastPaint = 0;
  }

  function resize() {
    const { clientWidth, clientHeight } = canvas;
    if (!clientWidth || !clientHeight) return;
    width = clientWidth;
    height = clientHeight;
    const pixelRatio = Math.min(window.devicePixelRatio || 1, 1.6);
    canvas.width = Math.round(width * pixelRatio);
    canvas.height = Math.round(height * pixelRatio);
    context.setTransform(pixelRatio, 0, 0, pixelRatio, 0, 0);

    const count = Math.max(22, Math.min(100, Math.round(width * height / 11500)));
    if (particles.length > count) particles.length = count;
    while (particles.length < count) {
      particles.push({
        x: Math.random(),
        y: Math.random(),
        dx: (Math.random() - 0.5) * 11,
        speed: 3 + Math.random() * 9,
        radius: 0.55 + Math.random() * 0.95,
        alpha: 0.3 + Math.random() * 0.53,
        phase: Math.random() * Math.PI * 2,
        color: colors[Math.floor(Math.random() * colors.length)],
      });
    }
    draw(lastPaint);
    refresh();
  }

  resize();
  if ('ResizeObserver' in window) new ResizeObserver(resize).observe(canvas);
  else window.addEventListener('resize', resize, { passive: true });
  if ('IntersectionObserver' in window) {
    new IntersectionObserver(([entry]) => {
      visible = entry.intersectionRatio >= 0.1;
      refresh();
    }, { threshold: 0.1 }).observe(canvas);
  }
  document.addEventListener('visibilitychange', refresh);
  motion.addEventListener('change', refresh);
}
