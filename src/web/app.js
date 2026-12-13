// The pages (rows, back, the message) with larp's actions.
// home: install (or "installed", quiet) beside options. options: back, uninstall, and "start on launch" with a switch.
// The on/off switch for larp itself sits in the lower right on every page.
const $ = (s) => document.querySelector(s);
const esc = (s) => String(s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

const mfRow = (attr, label, d, cls = "") => `<button class="mf-row mf-in${cls}" ${attr} style="--d:${d}s"><span class="mf-l">${label}</span>`
  + `<span class="mf-line"></span></button>`;
const mfBack = (to) => `<button class="mf-back mf-in" data-k="back" data-go="${to}" style="--d:0s"><span aria-hidden="true">&larr;</span> back</button>`;
// a switch: green with the knob right when on, red with the knob left when off. A click asks for the other state.
// (act: the action for each state; extra: more classes, e.g. "corner" for the one in the lower right)
const sw = (on, actOn, actOff, title, d, extra = "") =>
  `<button class="tg ${on ? "on" : "off"} ${extra} mf-in"${extra === "corner" ? ` data-k="switch"` : ""} data-act="${on ? actOff : actOn}" title="${title}" style="--d:${d}s"><span class="tg-k"></span></button>`;

let page = "home", status = null, auto = false, busy = false;
// the state from main: { state: "on" | "off" | "not installed", autostart: true | false }
const take = (s) => { status = s.state; auto = s.autostart; };

// one message at a time: a new one replaces the one showing, and the old one's timers are dropped
let toastTimers = [];
function toast(text) {
  const box = $("#toasts"), t = document.createElement("div");
  toastTimers.forEach(clearTimeout);
  t.className = "toast";
  t.innerHTML = `<span>${esc(text)}</span>`;
  box.replaceChildren(t);
  // (long enough to read: 3 seconds, and more for a long message)
  toastTimers = [setTimeout(() => {
    t.classList.add("out");
    toastTimers.push(setTimeout(() => t.remove(), 450));
  }, Math.max(3000, text.length * 70))];
}

function draw(fresh) {
  const col = $("#mf-col"), inst = status === "on" || status === "off";
  let h;
  if (page === "options") {
    h = mfBack("home") + `<nav class="mf-list">`
      + (inst ? mfRow(`data-k="uninstall" data-go="uninstall"`, "uninstall", 0.05) : "")
      + `<div class="opt mf-in" data-k="launch" style="--d:.1s"><span class="opt-l">start on launch</span>`
      + sw(auto, "autostart", "autostart", auto ? "larp will start automatically when you start your PC" : "larp won't start automatically when you start your PC", 0.1)
      + `</div></nav>`;
  } else if (page === "uninstall") {
    // uninstall: the service only, or it and every trace of this app (the app closes)
    h = mfBack("options") + `<nav class="mf-list">`
      + (inst ? mfRow(`data-k="un-larp" data-act="uninstall"`, "uninstall larp", 0.05) : "")
      + mfRow(`data-k="un-all" data-act="purge"`, "'' and delete everything", 0.1)
      + `</nav>`;
  } else {
    // before larp is installed: only install; options comes after
    h = inst
      ? `<nav class="mf-pairs">` + mfRow(`data-k="install" disabled`, "installed", 0, " done")
        + mfRow(`data-k="options" data-go="options"`, "options", 0.05) + `</nav>`
      : `<nav class="mf-pairs">` + mfRow(`data-k="install" data-act="install"`, "install", 0) + `</nav>`;
  }
  if (fresh || col.dataset.h !== h) {
    col.dataset.h = h;
    col.classList.toggle("still", !fresh);  // (a redraw after a click or a status change: no entrance again)
    col.innerHTML = h;
    place(col);
  }
  // larp's switch: on the home page only, drawn on its own so a status change does not replay the page's entrance
  const corner = $("#corner");
  const c = page !== "home" ? ""
    : sw(status === "on", "on", "off", status === "on" ? "turn off" : "turn on", 0.15, "corner");
  if (corner.dataset.h !== c) {
    corner.classList.toggle("still", !fresh && !!corner.dataset.h);
    corner.dataset.h = c;
    corner.innerHTML = c;
    place(corner);
  }
}

function go(to) {
  page = to;
  draw(true);
}

// the poll: one at a time, and its answer is dropped when an action started while it was out (it would be stale and put
// a switch back for a moment)
let polling = false, seq = 0;
async function refresh() {
  if (polling) return;
  polling = true;
  const mine = seq;
  try {
    const s = await window.larp.status();
    if (busy || mine !== seq) return;
    take(s);
    draw(false);
  } finally { polling = false; }
}

async function act(name, button) {
  if (busy) return;
  busy = true;
  seq++;
  // a switch moves at once (larp's only when it is installed); the real state follows when the action is done
  if (button && button.classList.contains("tg") && (name === "autostart" || status !== "not installed")) {
    button.classList.toggle("on");
    button.classList.toggle("off");
  }
  // (install tests the strategies and the DNS, which takes 10 to 20 seconds)
  if (name === "install" && button) button.querySelector(".mf-l").textContent = "installing";
  try {
    const r = await window.larp.act(name);
    // messages: larp's own switch, what install found, and anything that went wrong
    if (r.text && (!r.ok || name === "on" || name === "off" || name === "install")) toast(r.text);
  } finally {
    // (the page shows the real state before it takes the next click)
    take(await window.larp.status());
    if (name === "uninstall") page = "home";
    draw(name === "uninstall");
    busy = false;
  }
}

// where every item sits (window pixels of its top-left corner, x from the left, y from the top)
// (a third number, if there is one, is a width)
const POS = { install: [75, 85], options: [75, 182], switch: [321, 345], back: [75, 83], uninstall: [289, 342], launch: [75, 126],
  "un-larp": [75, 126], "un-all": [75, 182] };
function place(root) {
  for (const e of root.querySelectorAll("[data-k]")) {
    const [x, y, w] = POS[e.dataset.k];
    Object.assign(e.style, { position: "fixed", left: `${x}px`, top: `${y}px`, right: "auto", bottom: "auto", margin: "0" });
    if (!e.classList.contains("tg")) e.style.width = w ? `${w}px` : "max-content";
  }
}

// hover hints after 300ms (the built-in title hint waits for Windows' 500ms and cannot be changed): every title is
// moved to data-tip the first time the mouse is over it, and shown in #tip under the pointer, as Windows draws them
let tipTimer = 0, tipEl = null;
const tipHide = () => { clearTimeout(tipTimer); tipEl = null; $("#tip").hidden = true; };
window.addEventListener("mouseover", (e) => {
  const el = e.target.closest("[title], [data-tip]");
  if (!el || el === tipEl) return;  // (moving onto a child of the same item does not start over)
  if (el.title) { el.dataset.tip = el.title; el.removeAttribute("title"); }
  tipHide();
  tipEl = el;
  const x = e.clientX, y = e.clientY;
  tipTimer = setTimeout(() => {
    const tip = $("#tip");
    tip.textContent = el.dataset.tip;
    tip.hidden = false;
    tip.style.left = "0px"; tip.style.top = "0px";  // (measured at the left edge, so it is not squeezed into a column)
    const w = tip.offsetWidth, h = tip.offsetHeight;
    tip.style.left = `${Math.max(4, Math.min(x, innerWidth - w - 4))}px`;
    tip.style.top = `${y + 20 + h > innerHeight - 4 ? y - h - 6 : y + 20}px`;
  }, 300);
});
window.addEventListener("mouseout", (e) => { if (tipEl && !tipEl.contains(e.relatedTarget)) tipHide(); });
window.addEventListener("mousedown", tipHide);

// no Ctrl+wheel zoom: the page is a fixed 400x400
window.addEventListener("wheel", (e) => { if (e.ctrlKey) e.preventDefault(); }, { passive: false });

window.addEventListener("DOMContentLoaded", async () => {
  $("#wc").addEventListener("click", (e) => {
    const b = e.target.closest("[data-win]");
    if (b) window.larp.win(b.dataset.win);
  });
  $("#mf").addEventListener("click", (e) => {
    const b = e.target.closest("[data-act], [data-go]");
    if (!b) return;
    if (b.dataset.go) go(b.dataset.go);
    else act(b.dataset.act, b);
  });
  take(await window.larp.status());
  draw(true);
  setInterval(() => { if (!busy) refresh(); }, 1500);  // (follows changes made outside the app too)
});
