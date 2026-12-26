// Hero demo: a simulated CPU temperature moves along a fan curve (temperature -> power); the logo fan spins at that
// power and the card warms up with the temperature. Dragging, the slider or the button takes over from the simulation.
(() => {
  const NS = "http://www.w3.org/2000/svg";
  const X0 = 52, X1 = 464, Y0 = 250, Y1 = 34;
  const T_MIN = 20, T_MAX = 100;
  // Below 30 °C the fan stands still (LinFan's silent stop); full power from 85 °C.
  const points = [[20, 0], [30, 0], [45, 22], [60, 45], [75, 76], [85, 100], [100, 100]];
  const MAX_DEG_PER_S = 1080;

  const $ = (id) => document.getElementById(id);
  const slider = $("temp");
  const plot = $("plot");
  const rotor = $("rotor");
  const reduceMotion = window.matchMedia("(prefers-reduced-motion: reduce)");

  const sx = (t) => X0 + (t - T_MIN) / (T_MAX - T_MIN) * (X1 - X0);
  const sy = (p) => Y0 - p / 100 * (Y0 - Y1);

  // Monotone cubic interpolation (Fritsch-Carlson): smooth, and never overshoots below 0 % or above 100 %.
  const n = points.length;
  const d = [];
  for (let i = 0; i < n - 1; i++) {
    d.push((points[i + 1][1] - points[i][1]) / (points[i + 1][0] - points[i][0]));
  }
  const m = [d[0]];
  for (let i = 1; i < n - 1; i++) m.push(d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2);
  m.push(d[n - 2]);
  for (let i = 0; i < n - 1; i++) {
    if (d[i] === 0) { m[i] = 0; m[i + 1] = 0; continue; }
    const a = m[i] / d[i], b = m[i + 1] / d[i], s = a * a + b * b;
    if (s > 9) { const k = 3 / Math.sqrt(s); m[i] = k * a * d[i]; m[i + 1] = k * b * d[i]; }
  }

  function power(t) {
    t = Math.min(T_MAX, Math.max(T_MIN, t));
    let i = 0;
    while (i < n - 2 && t > points[i + 1][0]) i++;
    const [xa, ya] = points[i], [xb, yb] = points[i + 1];
    const h = xb - xa, u = (t - xa) / h;
    const h00 = 2 * u ** 3 - 3 * u ** 2 + 1, h10 = u ** 3 - 2 * u ** 2 + u;
    const h01 = -2 * u ** 3 + 3 * u ** 2, h11 = u ** 3 - u ** 2;
    return Math.min(100, Math.max(0, h00 * ya + h10 * h * m[i] + h01 * yb + h11 * h * m[i + 1]));
  }

  function el(name, attrs, parent) {
    const node = document.createElementNS(NS, name);
    for (const [k, v] of Object.entries(attrs)) node.setAttribute(k, v);
    parent.appendChild(node);
    return node;
  }

  const grid = $("grid");
  for (let t = 20; t <= 100; t += 20) {
    el("line", { x1: sx(t), x2: sx(t), y1: Y1, y2: Y0 }, grid);
    el("text", { x: sx(t), y: Y0 + 20, "text-anchor": "middle" }, grid).textContent = `${t}`;
  }
  for (let p = 0; p <= 100; p += 25) {
    el("line", { x1: X0, x2: X1, y1: sy(p), y2: sy(p) }, grid);
    el("text", { x: X0 - 8, y: sy(p) + 4, "text-anchor": "end" }, grid).textContent = `${p}`;
  }
  el("text", { x: X1, y: Y0 + 40, "text-anchor": "end" }, grid).textContent = "Temperature (°C)";
  el("text", { x: 4, y: 14, "text-anchor": "start" }, grid).textContent = "Fan power (%)";

  let line = "";
  for (let t = T_MIN; t <= T_MAX; t += 0.5) line += `${line ? "L" : "M"}${sx(t).toFixed(1)} ${sy(power(t)).toFixed(1)}`;
  $("curve").setAttribute("d", line);
  $("curve-fill").setAttribute("d", `${line}L${X1} ${Y0}L${X0} ${Y0}Z`);

  const card = $("instrument"), toggle = $("sim-toggle");
  const point = $("point"), gx = $("guide-x"), gy = $("guide-y");
  const tempOut = $("temp-out"), powerOut = $("power-out");

  // Card tint: cool blue at idle, amber under load, red when hot - the same colours as the curve's gradient.
  const tints = [[45, [56, 189, 248], 0.10], [70, [245, 158, 11], 0.20], [90, [239, 68, 68], 0.30]];
  function tint(t) {
    if (t <= tints[0][0]) return [tints[0][1], tints[0][2]];
    for (let i = 1; i < tints.length; i++) {
      if (t <= tints[i][0]) {
        const [ta, ca, aa] = tints[i - 1], [tb, cb, ab] = tints[i], k = (t - ta) / (tb - ta);
        return [ca.map((c, j) => Math.round(c + (cb[j] - c) * k)), aa + (ab - aa) * k];
      }
    }
    const lastTint = tints[tints.length - 1];
    return [lastTint[1], lastTint[2]];
  }

  let temp = 26, currentPower = 0, angle = 0;
  function show(t) {
    temp = t;
    const p = power(t);
    currentPower = p;
    const x = sx(t), y = sy(p);
    point.setAttribute("cx", x); point.setAttribute("cy", y);
    gx.setAttribute("x1", x); gx.setAttribute("x2", x); gx.setAttribute("y1", y); gx.setAttribute("y2", Y0);
    gy.setAttribute("x1", X0); gy.setAttribute("x2", x); gy.setAttribute("y1", y); gy.setAttribute("y2", y);
    const label = `${Math.round(t)} °C`;
    const stopped = p <= 0;
    const pow = stopped ? "stopped" : `${Math.max(1, Math.round(p))} %`;
    tempOut.textContent = label;
    powerOut.textContent = pow;
    slider.value = Math.round(t);
    slider.setAttribute("aria-valuetext", `${label}, ${stopped ? "fan stopped" : `fan power ${pow}`}`);
    const [rgb, alpha] = tint(t);
    card.style.setProperty("--tint", `rgb(${rgb.join(" ")} / ${alpha.toFixed(3)})`);
    wake();
  }

  // The simulated machine: idle, light work and full load in turn. The temperature follows the load with thermal
  // inertia - faster when heating than when cooling - so the fan ramps up and down the way a real one does.
  const phases = [
    { weight: 5, min: 36, max: 46, secs: [4, 7] },
    { weight: 3, min: 50, max: 62, secs: [3, 5] },
    { weight: 2, min: 70, max: 90, secs: [3, 6] },
  ];
  const rand = (a, b) => a + Math.random() * (b - a);
  let simulating = false, target = 58, phaseEnds = 0, prevPhase = -1;
  function nextPhase(now) {
    let i;
    do {
      let r = Math.random() * phases.reduce((sum, ph) => sum + ph.weight, 0);
      i = phases.findIndex((ph) => (r -= ph.weight) < 0);
    } while (i === prevPhase);
    prevPhase = i;
    const ph = phases[i];
    target = rand(ph.min, ph.max);
    phaseEnds = now + rand(ph.secs[0], ph.secs[1]) * 1000;
  }

  function setSimulating(on) {
    simulating = on;
    toggle.textContent = on ? "Pause" : "Play";
    toggle.setAttribute("aria-label", on ? "Pause the simulation" : "Play the simulation");
    if (on) wake();
  }
  toggle.addEventListener("click", () => setSimulating(!simulating));

  // The simulation runs only while the card is on screen.
  let visible = true;
  new IntersectionObserver(([entry]) => { visible = entry.isIntersecting; if (visible) wake(); }).observe(card);

  let running = false, last = 0;
  function wake() {
    if (!running) { running = true; last = 0; requestAnimationFrame(frame); }
  }
  function frame(now) {
    const dt = last ? Math.min(0.1, (now - last) / 1000) : 0;
    last = now;
    const sim = simulating && visible;
    if (sim && dt > 0) {
      if (now >= phaseEnds) nextPhase(now);
      const tau = target > temp ? 1.4 : 2.6;
      show(temp + (target - temp) * (1 - Math.exp(-dt / tau)) + rand(-0.15, 0.15) * dt * 10);
    }
    const spin = currentPower > 0 && !reduceMotion.matches;
    if (spin && dt > 0) {
      angle = (angle + currentPower / 100 * MAX_DEG_PER_S * dt) % 360;
      rotor.style.transform = `rotate(${angle.toFixed(2)}deg)`;
    }
    if (sim || spin) requestAnimationFrame(frame);
    else running = false;
  }

  function takeOver() { if (simulating) setSimulating(false); }
  slider.addEventListener("focus", takeOver);
  slider.addEventListener("input", () => { takeOver(); show(+slider.value); });

  // Dragging on the graph sets the temperature too.
  function fromPointer(e) {
    const pt = new DOMPoint(e.clientX, e.clientY).matrixTransform(plot.getScreenCTM().inverse());
    show(Math.round(Math.min(T_MAX, Math.max(T_MIN, T_MIN + (pt.x - X0) / (X1 - X0) * (T_MAX - T_MIN)))));
  }
  plot.addEventListener("pointerdown", (e) => { takeOver(); plot.setPointerCapture(e.pointerId); fromPointer(e); });
  plot.addEventListener("pointermove", (e) => { if (plot.hasPointerCapture(e.pointerId)) fromPointer(e); });

  // With reduced motion nothing moves on its own: a fixed point on the curve, Play starts the simulation.
  if (reduceMotion.matches) {
    show(58);
    setSimulating(false);
  } else {
    show(26);
    phaseEnds = performance.now() + 4000;
    setSimulating(true);
  }
})();
