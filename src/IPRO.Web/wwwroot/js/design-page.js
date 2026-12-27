// 808 (decision 83, the owner 2026-12-27): the portal's Design page. Step 1 is the gallery: one list of designs, the
// ones recommended for the adviser's kind of business first, every design open to everyone. Step 2 shows the
// adviser's OWN pages in the design they picked, with the colours, font and shapes beside that live view, because
// "deciding on color/etc is too early" before the site is seen. Nothing is stored until Use this design.
(function () {
  "use strict";

  const root = document.getElementById("designPage");
  if (!root || !window.IproDesignPicture) return;
  const { picture, escapeHtml } = window.IproDesignPicture;

  function read(id) {
    try { return JSON.parse(document.getElementById(id).textContent || "{}"); } catch { return {}; }
  }
  const designs = read("designData");
  const current = read("designCurrent");
  const items = Array.isArray(designs.items) ? designs.items : [];
  const fonts = Array.isArray(designs.fonts) ? designs.fonts : [];
  const SEARCH_FROM = 9;
  const DOT = " " + String.fromCharCode(183) + " ";

  const gallery = document.getElementById("designGallery");
  const grid = document.getElementById("designGrid");
  const search = document.getElementById("designSearch");
  const searchRow = document.getElementById("designSearchRow");
  const found = document.getElementById("designFound");
  const adjust = document.getElementById("designAdjust");
  const frame = document.getElementById("designFrame");
  const status = document.getElementById("designStatus");
  const choiceField = document.getElementById("designChoice");
  const nameOut = document.getElementById("designName");
  const controls = document.getElementById("designControls");

  const layoutWord = (item) => (item.layout === "classic" ? "Classic layout" : item.layout === "editorial" ? "Editorial layout" : "Modern layout");
  const fontName = (list) => (fonts.find((f) => f.list === list) || {}).name || "";
  const buttonsWord = (b) => (b === "square" ? "Square buttons" : b === "pill" ? "Pill buttons" : "Rounded buttons");

  // A design's own values as a choice. The header's three settings are the website's own, so they stay as they are.
  function own(item) {
    const look = item.look || {};
    return {
      template: item.key,
      accent: look.accent, background: look.background, font: look.font,
      headingSize: look.headingSize, bodySize: look.bodySize, buttons: look.buttons,
      spacing: look.spacing, heroStyle: look.heroStyle,
      headerStyle: current.headerStyle || "standard", logoPosition: current.logoPosition || "left", logoSize: current.logoSize || "medium"
    };
  }

  function matches(item, words) {
    if (!words) return true;
    const look = item.look || {};
    const text = [item.name, layoutWord(item), fontName(look.font), look.font, (item.recommended ? "recommended" : "")].join(" ").toLowerCase();
    return words.split(/\s+/).every((w) => text.includes(w));
  }

  function card(item) {
    const look = item.look || {};
    const meta = [layoutWord(item), fontName(look.font), buttonsWord(look.buttons)].filter(Boolean).join(DOT);
    const now = item.key === current.template;
    return `<button type="button" class="design-card${now ? " is-current" : ""}" data-design="${escapeHtml(item.key)}">
      <span class="design-card__picture">${picture(item)}</span>
      <span class="design-card__name">${escapeHtml(item.name)}</span>
      <span class="design-card__meta">${escapeHtml(meta)}</span>
      ${now ? '<span class="design-card__now">On your website now</span>' : ""}
    </button>`;
  }

  function renderGallery() {
    const words = (search && search.value ? search.value : "").trim().toLowerCase();
    const shown = items.filter((i) => matches(i, words));
    const recommended = shown.filter((i) => i.recommended);
    const rest = shown.filter((i) => !i.recommended);
    const family = root.dataset.family || "";
    let html = "";
    if (recommended.length) {
      html += `<h2 class="design-group">Recommended for your business${family ? `<span class="design-group__family">${escapeHtml(family)}</span>` : ""}</h2>
        <div class="design-grid">${recommended.map(card).join("")}</div>`;
    }
    if (rest.length) {
      html += `<h2 class="design-group">${recommended.length ? "More designs" : "Designs"}</h2>
        <div class="design-grid">${rest.map(card).join("")}</div>`;
    }
    if (!shown.length) html = '<p class="text-muted mb-0">No design matches those words. Try a colour, a layout or a font.</p>';
    grid.innerHTML = html;
    if (found) found.textContent = words ? `${shown.length} of ${items.length} designs` : "";
  }

  let choice = null;
  let item = null;
  let timer = 0;

  function previewUrl() {
    return root.dataset.preview + "?choice=" + encodeURIComponent(JSON.stringify(choice));
  }

  function showPreview() {
    status.textContent = "Drawing your pages...";
    frame.src = previewUrl();
    choiceField.value = JSON.stringify(choice);
  }

  function later() {
    window.clearTimeout(timer);
    timer = window.setTimeout(showPreview, 300);
  }

  function option(value, label, selected) {
    return `<option value="${escapeHtml(value)}"${selected ? " selected" : ""}>${escapeHtml(label)}</option>`;
  }

  function select(id, label, key, options) {
    return `<div class="design-field"><label class="form-label" for="${id}">${label}</label>
      <select class="form-select form-select-sm" id="${id}" data-key="${key}">${options.map((o) => option(o[0], o[1], String(choice[key]) === String(o[0]))).join("")}</select></div>`;
  }

  function renderControls() {
    const ownFont = (item.look || {}).font || "";
    const fontOptions = [[ownFont, "The design's own"]].concat(fonts.filter((f) => f.list !== ownFont).map((f) => [f.list, f.name]));
    if (choice.font && !fontOptions.some((o) => o[0] === choice.font)) fontOptions.push([choice.font, "Your website's present font"]);
    controls.innerHTML = `
      <div class="design-field"><label class="form-label" for="dc-accent">Main colour</label>
        <input type="color" class="form-control form-control-color w-100" id="dc-accent" data-key="accent" value="${escapeHtml(choice.accent)}"></div>
      <div class="design-field"><label class="form-label" for="dc-background">Page background</label>
        <input type="color" class="form-control form-control-color w-100" id="dc-background" data-key="background" value="${escapeHtml(choice.background)}"></div>
      ${select("dc-font", "Font", "font", fontOptions)}
      <div class="design-field"><label class="form-label" for="dc-heading">Heading size (14 to 40)</label>
        <input type="number" class="form-control form-control-sm" id="dc-heading" data-key="headingSize" data-number="1" min="14" max="40" value="${Number(choice.headingSize)}"></div>
      <div class="design-field"><label class="form-label" for="dc-body">Text size (12 to 24)</label>
        <input type="number" class="form-control form-control-sm" id="dc-body" data-key="bodySize" data-number="1" min="12" max="24" value="${Number(choice.bodySize)}"></div>
      ${select("dc-buttons", "Buttons", "buttons", [["rounded", "Rounded"], ["square", "Square"], ["pill", "Pill"]])}
      ${select("dc-spacing", "Space between sections", "spacing", [["compact", "Compact"], ["comfortable", "Comfortable"], ["spacious", "Spacious"]])}
      ${select("dc-hero", "Top banner style", "heroStyle", [["gradient", "Colour gradient"], ["clean", "Clean"], ["classic", "Classic"]])}`;
  }

  function open(key, start) {
    item = items.find((i) => i.key === key);
    if (!item) return false;
    choice = start || (key === current.template ? Object.assign({}, current) : own(item));
    nameOut.textContent = item.name;
    renderControls();
    gallery.hidden = true;
    adjust.hidden = false;
    fit();
    showPreview();
    document.getElementById("designAdjustHeading").focus();
    window.scrollTo(0, 0);
    return true;
  }

  function back() {
    adjust.hidden = true;
    gallery.hidden = false;
    frame.src = "about:blank";
    renderGallery();
    const again = item && grid.querySelector(`[data-design="${CSS.escape(item.key)}"]`);
    if (again) again.focus();
  }

  grid.addEventListener("click", (event) => {
    const button = event.target.closest("[data-design]");
    if (button) open(button.dataset.design);
  });
  if (search) search.addEventListener("input", renderGallery);

  controls.addEventListener("change", (event) => {
    const field = event.target.closest("[data-key]");
    if (!field) return;
    const key = field.dataset.key;
    if (field.dataset.number) {
      const n = Math.round(Number(field.value));
      const min = Number(field.min), max = Number(field.max);
      if (!field.value.trim() || !Number.isFinite(n)) { field.value = choice[key]; return; }
      choice[key] = Math.min(max, Math.max(min, n));
      field.value = choice[key];
    } else {
      choice[key] = field.value;
    }
    later();
  });
  // A colour box says its value while it is dragged; the page follows a moment after the last move.
  controls.addEventListener("input", (event) => {
    const field = event.target.closest('input[type="color"][data-key]');
    if (!field) return;
    choice[field.dataset.key] = field.value;
    later();
  });

  frame.addEventListener("load", () => { if (frame.src !== "about:blank") status.textContent = "This is your own website in this design. Nothing has changed yet."; });

  document.getElementById("designBack").addEventListener("click", back);
  document.getElementById("designOwn").addEventListener("click", () => {
    choice = own(item);
    renderControls();
    showPreview();
  });
  // The live view is drawn at a real screen's width (a computer's 1280, a tablet's 768, a phone's 390) and made
  // smaller to fit the room there is, so "Computer" shows the website as a computer shows it, not its phone layout.
  const WIDTHS = { computer: 1280, tablet: 768, phone: 390 };
  function fit() {
    const view = frame.parentElement;
    const logical = WIDTHS[view.dataset.view] || WIDTHS.computer;
    const room = Math.max(200, view.clientWidth - 20);
    const scale = Math.min(1, room / logical);
    const height = Math.max(480, Math.round(window.innerHeight * 0.72));
    frame.style.transformOrigin = "top left";
    frame.style.width = logical + "px";
    frame.style.height = Math.round(height / scale) + "px";
    frame.style.transform = scale < 1 ? "scale(" + scale.toFixed(4) + ")" : "none";
    frame.style.marginLeft = scale < 1 ? "0" : Math.max(0, Math.round((room - logical) / 2)) + "px";
    view.style.height = (height + 20) + "px";
  }
  root.querySelectorAll("[data-width]").forEach((button) => button.addEventListener("click", () => {
    frame.parentElement.dataset.view = button.dataset.width;
    root.querySelectorAll("[data-width]").forEach((b) => b.setAttribute("aria-pressed", b === button ? "true" : "false"));
    fit();
  }));
  window.addEventListener("resize", fit);

  if (searchRow) searchRow.hidden = items.length < SEARCH_FROM;
  renderGallery();
  const first = root.dataset.open === "current" ? current.template : root.dataset.open;
  if (first) open(first);
})();
