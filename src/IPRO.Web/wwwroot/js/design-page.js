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
  // 814: by design key, the kinds of business a design is recommended for and its description, for the Find box.
  const searchWords = read("designWords");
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
  // 810 (decision 84): the page as step 2 of the guided set-up. Three designs are shown first, each on the adviser's
  // own website; the rest are one click away; the colour and the font are a few ready choices.
  const setup = root.dataset.setup === "1";
  // In the set-up each view shows the wording written from the adviser's answers (laid over the view only).
  const draftPart = setup ? "&draft=true" : "";
  let firstKeys = [];
  try { firstKeys = JSON.parse(root.dataset.first || "[]"); } catch { firstKeys = []; }
  const firstBox = document.getElementById("designFirst");
  const allBox = document.getElementById("designAll");
  const seeAll = document.getElementById("designSeeAll");
  // Colours that read well as a main colour on a light page, offered beside the design's own.
  const READY_COLOURS = ["#1457d9", "#0b5cab", "#0f766e", "#276749", "#b42318", "#c2410c", "#8a5a2b", "#6d28d9", "#1b3a5c", "#272c30"];
  const READY_FONTS = ["Open Sans", "Lato", "Montserrat", "Merriweather", "Playfair Display"];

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
    const text = [item.name, layoutWord(item), fontName(look.font), look.font, (item.recommended ? "recommended" : ""), searchWords[item.key] || ""].join(" ").toLowerCase();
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
    // 811: in its group the design the website has now comes first (the owner: "shouldnt 'on your website now' be
    // at the top instead of the middle"); the others keep their order.
    const nowFirst = (a, b) => (b.key === current.template ? 1 : 0) - (a.key === current.template ? 1 : 0);
    const recommended = shown.filter((i) => i.recommended).sort(nowFirst);
    const rest = shown.filter((i) => !i.recommended).sort(nowFirst);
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

  // A design as the website would wear it: the site's own values when it is the design on the website now.
  function startOf(one) {
    return one.key === current.template ? Object.assign({}, current) : own(one);
  }

  function renderFirst() {
    if (!firstBox) return;
    const first = firstKeys.map((k) => items.find((i) => i.key === k)).filter(Boolean);
    firstBox.innerHTML = first.map((one) => {
      const now = one.key === current.template;
      const src = root.dataset.preview + "?choice=" + encodeURIComponent(JSON.stringify(startOf(one))) + draftPart;
      return `<div class="design-live${now ? " is-current" : ""}">
        <div class="design-live__view" data-design="${escapeHtml(one.key)}"><iframe src="${escapeHtml(src)}" title="Your website in ${escapeHtml(one.name)}" loading="lazy" tabindex="-1" aria-hidden="true"></iframe></div>
        <div class="design-live__body">
          <div class="design-live__name">${escapeHtml(one.name)}</div>
          <div class="small text-muted">${now ? "On your website now" : (one.recommended ? "Recommended for your business" : escapeHtml(layoutWord(one)))}</div>
          <button type="button" class="btn btn-primary mt-1" data-design="${escapeHtml(one.key)}">Choose ${escapeHtml(one.name)}</button>
        </div>
      </div>`;
    }).join("");
    fitFirst();
  }

  // Each small view is the real page at a computer's width, made smaller to fit its card.
  function fitFirst() {
    if (!firstBox) return;
    firstBox.querySelectorAll(".design-live__view").forEach((view) => {
      const scale = view.clientWidth / 1280;
      const inner = view.querySelector("iframe");
      if (inner && scale > 0) inner.style.transform = "scale(" + scale.toFixed(4) + ")";
    });
  }

  // 811: the page of the website the live view is on (0 = Home). The view's own menu moves it (_PreviewLinks puts
  // the page's number in the frame's address); the next change beside the view used to draw Home again.
  let shownPage = 0;
  const previewPath = new URL(root.dataset.preview, window.location.href).pathname.toLowerCase();

  function previewUrl() {
    return root.dataset.preview + "?choice=" + encodeURIComponent(JSON.stringify(choice)) + draftPart + (shownPage > 0 ? "&page=" + shownPage : "");
  }

  // 811: what Use this design posts is the choice as it is NOW. The hidden field used to be written only when the
  // view was drawn, a moment after a change, so a change followed at once by Use this design posted the old choice.
  function keepChoice() {
    choiceField.value = choice ? JSON.stringify(choice) : "";
  }

  function say(text, problem) {
    status.textContent = text;
    status.className = problem ? "small text-danger fw-semibold" : "small text-muted";
  }

  function showPreview() {
    say("Drawing your pages...", false);
    keepChoice();
    frame.src = previewUrl();
  }

  function later() {
    keepChoice();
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
    // The finer controls stay open once the adviser has opened them, through every redraw.
    const moreOpen = !!(document.getElementById("dc-more") || {}).open;
    const ownFont = (item.look || {}).font || "";
    const fontOptions = [[ownFont, "The design's own"]].concat(fonts.filter((f) => f.list !== ownFont).map((f) => [f.list, f.name]));
    if (choice.font && !fontOptions.some((o) => o[0] === choice.font)) fontOptions.push([choice.font, "Your website's present font"]);
    if (setup) {
      const ownAccent = ((item.look || {}).accent || "").toLowerCase();
      const colours = [ownAccent].concat(READY_COLOURS.filter((c) => c !== ownAccent)).filter(Boolean).slice(0, 8);
      if (choice.accent && !colours.includes(String(choice.accent).toLowerCase())) colours.push(String(choice.accent).toLowerCase());
      const few = fontOptions.filter((o, index) => index === 0 || READY_FONTS.includes(o[1]) || o[0] === choice.font);
      controls.innerHTML = `
        <div class="design-field"><div class="form-label" id="dc-colours">Main colour</div>
          <div class="design-swatches" role="group" aria-labelledby="dc-colours">${colours.map((c, index) =>
            `<button type="button" class="design-swatch" data-accent="${escapeHtml(c)}" style="background:${escapeHtml(c)}" aria-pressed="${String(choice.accent).toLowerCase() === c ? "true" : "false"}" aria-label="${index === 0 ? "The design's own colour" : "Colour " + escapeHtml(c)}" title="${index === 0 ? "The design's own colour" : escapeHtml(c)}"></button>`).join("")}</div></div>
        ${select("dc-font", "Font", "font", few)}
        <p class="small text-muted">More colours, sizes and shapes are under My Website, Design, whenever you want them.</p>`;
      return;
    }
    controls.innerHTML = `
      <div class="design-field"><label class="form-label" for="dc-accent">Main colour</label>
        <input type="color" class="form-control form-control-color w-100" id="dc-accent" data-key="accent" value="${escapeHtml(choice.accent)}"></div>
      <div class="design-field"><label class="form-label" for="dc-background">Page background</label>
        <input type="color" class="form-control form-control-color w-100" id="dc-background" data-key="background" value="${escapeHtml(choice.background)}"></div>
      ${select("dc-font", "Font", "font", fontOptions)}
      <details class="mb-2"${moreOpen ? " open" : ""} id="dc-more"><summary class="small fw-semibold text-primary mb-2" style="cursor:pointer">More options: sizes, buttons, spacing</summary>
      <div class="design-field"><label class="form-label" for="dc-heading">Heading size (14 to 40)</label>
        <input type="number" class="form-control form-control-sm" id="dc-heading" data-key="headingSize" data-number="1" min="14" max="40" value="${Number(choice.headingSize)}"></div>
      <div class="design-field"><label class="form-label" for="dc-body">Text size (12 to 24)</label>
        <input type="number" class="form-control form-control-sm" id="dc-body" data-key="bodySize" data-number="1" min="12" max="24" value="${Number(choice.bodySize)}"></div>
      ${select("dc-buttons", "Buttons", "buttons", [["rounded", "Rounded"], ["square", "Square"], ["pill", "Pill"]])}
      ${select("dc-spacing", "Space between sections", "spacing", [["compact", "Compact"], ["comfortable", "Comfortable"], ["spacious", "Spacious"]])}
      ${select("dc-hero", "Top banner style", "heroStyle", [["gradient", "Colour gradient"], ["clean", "Clean"], ["classic", "Classic"]]
        .concat(item.layout !== "classic" && item.layout !== "editorial" ? [["bright", "Bright: your main colour"], ["light", "Light: dark words on a light banner"]] : []))}
      </details>`;
  }

  function open(key, start) {
    item = items.find((i) => i.key === key);
    if (!item) return false;
    choice = start || startOf(item);
    shownPage = 0;
    keepChoice();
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
    fitFirst();
    const again = item && grid.querySelector(`[data-design="${CSS.escape(item.key)}"]`);
    if (again) again.focus();
  }

  grid.addEventListener("click", (event) => {
    const button = event.target.closest("[data-design]");
    if (button) open(button.dataset.design);
  });
  if (search) search.addEventListener("input", renderGallery);
  if (firstBox) firstBox.addEventListener("click", (event) => {
    const picked = event.target.closest("[data-design]");
    if (picked) open(picked.dataset.design);
  });
  if (seeAll && allBox) seeAll.addEventListener("click", () => {
    allBox.hidden = !allBox.hidden;
    seeAll.setAttribute("aria-expanded", allBox.hidden ? "false" : "true");
    if (!allBox.hidden) allBox.scrollIntoView({ behavior: "smooth", block: "start" });
  });
  controls.addEventListener("click", (event) => {
    const swatch = event.target.closest("[data-accent]");
    if (!swatch) return;
    choice.accent = swatch.dataset.accent;
    controls.querySelectorAll("[data-accent]").forEach((b) => b.setAttribute("aria-pressed", b === swatch ? "true" : "false"));
    later();
  });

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
  // 811: Use this design posts the choice as it stands at that moment (a box that was just left has already said
  // its value: leaving it comes before the press). With no design open there is nothing to post.
  choiceField.form.addEventListener("submit", (event) => {
    if (!choice) { event.preventDefault(); return; }
    keepChoice();
  });
  // A colour box says its value while it is dragged; the page follows a moment after the last move.
  controls.addEventListener("input", (event) => {
    const field = event.target.closest('input[type="color"][data-key]');
    if (!field) return;
    choice[field.dataset.key] = field.value;
    later();
  });

  // 810: while the pages are being written, ask every few seconds; when they are, draw the views again with them.
  const writingNote = document.getElementById("designWriting");
  if (setup && root.dataset.writing === "1" && root.dataset.writingUrl) {
    let tries = 0;
    const ask = window.setInterval(() => {
      fetch(root.dataset.writingUrl, { credentials: "same-origin", cache: "no-store" })
        .then((r) => (r.ok ? r.json() : null))
        .then((answer) => {
          tries += 1;
          if (answer && answer.writing && tries > 60) {
            // Three minutes: stop asking. Step 3 shows the wording when it arrives, or says why it did not.
            window.clearInterval(ask);
            if (writingNote) { writingNote.className = "alert alert-secondary border-0 py-2 small"; writingNote.textContent = "Your pages are taking longer than usual. Pick your design and go on; the next step shows them."; }
            return;
          }
          if (!answer || answer.writing) return;
          window.clearInterval(ask);
          root.dataset.writing = "0";
          if (writingNote) {
            writingNote.className = "alert alert-success border-0 py-2 small";
            writingNote.textContent = "Your pages are written. Each design now shows your own words. Nothing is on your website yet.";
          }
          renderFirst();
          if (choice) showPreview();
        })
        .catch(() => {});
    }, 3000);
  }

  // 811: what the view holds once it is drawn. A problem (a design withdrawn while this page was open) arrives as a
  // small page whose sentence carries a mark (WebsiteController.PreviewProblem): the sentence is shown above the
  // view, not "This is your own website". And the page the view is on is kept for the next change.
  frame.addEventListener("load", () => {
    if (frame.getAttribute("src") === "about:blank") return;
    let problem = "";
    try {
      const inside = frame.contentDocument;
      const mark = inside ? inside.getElementById("designPreviewProblem") : null;
      if (mark) problem = (mark.textContent || "").trim() || "This design cannot be shown. Choose another design.";
      const at = new URL(frame.contentWindow.location.href);
      if (!mark && at.pathname.toLowerCase() === previewPath) shownPage = Math.max(0, parseInt(at.searchParams.get("page") || "0", 10) || 0);
    } catch { /* a page the browser will not let this one read: nothing to learn from it */ }
    if (problem) say(problem, true);
    else if (root.dataset.noPages === "1") say("Your website has no published pages yet. This is a sample page in this design. Nothing has changed yet.", false);
    else say("This is your own website in this design. Nothing has changed yet.", false);
  });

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
  window.addEventListener("resize", () => { fit(); fitFirst(); });

  if (searchRow) searchRow.hidden = items.length < SEARCH_FROM;
  renderGallery();
  renderFirst();
  const first = root.dataset.open === "current" ? current.template : root.dataset.open;
  if (first) open(first);
})();
