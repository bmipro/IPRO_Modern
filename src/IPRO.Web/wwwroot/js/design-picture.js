// 808 (decisions 79 and 83): the small drawing of a design, the same in the portal's Design page and in the builder
// (this is the builder's own drawing code, js/host-designs.js there, kept word for word between the two marks, but for the picture's class name, so the
// two galleries cannot drift; a test compares them). A drawing is made from the design's own data, so a design
// SuperAdmin adds has its picture at once.
(function () {
  "use strict";

  function escapeHtml(value) {
    return String(value ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  }

  // --- the builder's drawing code: begin ---
  function colour(value, fallback) {
    const text = String(value ?? "").trim().toLowerCase();
    return /^#[0-9a-f]{6}$/.test(text) ? text : fallback;
  }

  function channels(hex) {
    const n = parseInt(hex.slice(1), 16);
    return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
  }

  // The colour a share of the way from one to the other.
  function mix(from, to, share) {
    const a = channels(from);
    const b = channels(to);
    return "#" + a.map((v, i) => Math.round(v + (b[i] - v) * share).toString(16).padStart(2, "0")).join("");
  }

  function luminance(hex) {
    const [r, g, b] = channels(hex).map((v) => {
      const c = v / 255;
      return c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4);
    });
    return 0.2126 * r + 0.7152 * g + 0.0722 * b;
  }

  // Dark ink on a light colour, white on a dark one.
  function inkOn(hex) {
    return luminance(hex) > 0.42 ? "#1b2530" : "#ffffff";
  }

  // A font list as iPro sends it (family names and commas), else none: the picture then keeps the page's font.
  function fontList(value) {
    const text = String(value ?? "").trim();
    return /^[A-Za-z0-9 ,'"\-]{1,200}$/.test(text) ? text : "";
  }

  function buttonRadius(buttons, height) {
    return buttons === "square" ? 0 : buttons === "pill" ? height / 2 : 3;
  }

  function lines(x, y, widths, fill, opacity, gap = 7) {
    return widths.map((w, i) => `<rect x="${x}" y="${y + i * gap}" width="${w}" height="3" rx="1.5" fill="${fill}" opacity="${opacity}"/>`).join("");
  }

  // A small drawing (240 by 150) of a home page in the design, after how iPro's three layouts really draw one:
  // every layout has a white top bar or side column with the business's name and the menu; the design's
  // background is the page around the sections; its accent colours the name, the buttons, the banner's picture and
  // the closing band. The font and the button shape are the design's own.
  function picture(item) {
    const look = (item && item.look) || {};
    const accent = colour(look.accent, "#1457d9");
    const background = colour(look.background, "#ffffff");
    const ink = inkOn(background);
    const onAccent = inkOn(accent);
    const font = fontList(look.font);
    const family = font ? ` font-family="${escapeHtml(font)}"` : "";
    const layout = item && (item.layout === "classic" || item.layout === "editorial") ? item.layout : "modern";
    const gap = look.spacing === "compact" ? -3 : look.spacing === "spacious" ? 4 : 0;
    const soft = mix(background, ink, 0.06);
    const dark = "#1b2530";
    const deep = mix(accent, "#000000", 0.68);
    const id = "hdp-" + String((item && item.key) || "x").replace(/[^a-z0-9-]/gi, "");
    const shade = `<defs><linearGradient id="${id}" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="${deep}"/><stop offset="1" stop-color="${accent}"/></linearGradient></defs>`;
    const menu = [168, 188, 208].map((x) => `<rect x="${x}" y="8" width="14" height="3" rx="1.5" fill="${dark}" opacity=".4"/>`).join("");
    let body = "";

    if (layout === "classic") {
      // A white side column with the name and the menu; beside it the page: a light banner with a picture, and a
      // closing band in the accent.
      const panel = mix(background, accent, 0.07);
      body = `<rect width="62" height="150" fill="#ffffff"/><rect x="62" width="1" height="150" fill="${dark}" opacity=".12"/>
        <rect x="8" y="11" width="40" height="5" rx="2" fill="${dark}" opacity=".85"/>
        ${lines(8, 30, [22, 28, 36, 24, 32], dark, ".42", 11)}
        <rect x="8" y="35.5" width="46" height="1.5" fill="${accent}"/>
        <rect x="70" y="10" width="162" height="${72 + gap}" rx="2" fill="${panel}"/>
        <text x="78" y="35" font-size="10.5" font-weight="700" fill="${inkOn(panel)}"${family}>Your business</text>
        ${lines(78, 44, [66, 54], inkOn(panel), ".3")}
        <rect x="78" y="61" width="40" height="11" rx="${buttonRadius(look.buttons, 11)}" fill="${accent}"/>
        <rect x="160" y="20" width="62" height="${50 + gap}" rx="3" fill="${accent}"/>
        ${lines(78, 94 + gap, [60, 48], ink, ".26")}${lines(160, 94 + gap, [62, 44], ink, ".26")}
        <rect x="70" y="${116 + gap}" width="162" height="${34 - gap}" fill="${accent}"/>
        <rect x="116" y="${123 + gap}" width="70" height="3" rx="1.5" fill="${onAccent}" opacity=".85"/>
        <rect x="136" y="${131 + gap}" width="30" height="8" rx="${buttonRadius(look.buttons, 8)}" fill="${onAccent}"/>`;
    } else if (layout === "editorial") {
      // A white top bar; a wide banner in two halves, the heading on white and one large picture; reading below.
      body = `${shade}<rect width="240" height="18" fill="#ffffff"/>
        <rect x="12" y="7" width="34" height="5" rx="2" fill="${accent}"/>${menu}
        <rect y="18" width="112" height="${76 + gap}" fill="#ffffff"/>
        <text x="12" y="45" font-size="12" font-weight="700" fill="${dark}"${family}>Your business</text>
        ${lines(12, 54, [82, 64], dark, ".3")}
        <rect x="12" y="71" width="42" height="11" rx="${buttonRadius(look.buttons, 11)}" fill="${accent}"/>
        <rect x="112" y="18" width="128" height="${76 + gap}" fill="url(#${id})"/>
        <circle cx="212" cy="38" r="8" fill="#ffffff" opacity=".22"/>
        <path d="M112 ${94 + gap} L156 54 L184 76 L206 62 L240 ${94 + gap} Z" fill="#ffffff" opacity=".13"/>
        <rect x="14" y="${106 + gap}" width="26" height="3" fill="${accent}"/>
        ${lines(14, 115 + gap, [96, 88, 92, 70], ink, ".26")}
        ${lines(126, 115 + gap, [100, 92, 84], ink, ".26")}`;
    } else {
      // A white top bar; a wide banner in the design's banner style with a picture at its side; three boxes; and a
      // closing band in the accent.
      // 810: drawn as the layout really draws it. Its banner is dark navy (shading into the design's colour for
      // "gradient") unless the design asks for "bright" (its own colour) or "light" (a light banner, dark words).
      const hs = look.heroStyle;
      const style = hs === "bright" || hs === "light" ? hs : hs === "clean" || hs === "classic" ? "deep" : "gradient";
      const navy = "#07142f";
      const banner = style === "bright" ? accent : style === "light" ? mix(background, accent, 0.1) : navy;
      const onBanner = style === "bright" || style === "light" ? inkOn(banner) : "#ffffff";
      const night = `<defs><linearGradient id="${id}n" x1="0" y1="0" x2="1" y2="0"><stop offset=".45" stop-color="${navy}"/><stop offset="1" stop-color="${accent}"/></linearGradient></defs>`;
      const fill = style === "gradient" ? `url(#${id}n)` : banner;
      const button = style === "light" ? accent : "#ffffff";
      body = `${style === "gradient" ? night : ""}<rect width="240" height="18" fill="#ffffff"/>
        <rect x="12" y="7" width="34" height="5" rx="2" fill="${accent}"/>${menu}
        <rect y="18" width="240" height="${62 + gap}" fill="${fill}"/>
        <text x="14" y="43" font-size="15" font-weight="700" fill="${onBanner}"${family}>Your business</text>
        ${lines(14, 51, [96], onBanner, ".6")}
        <rect x="14" y="60" width="46" height="12" rx="${buttonRadius(look.buttons, 12)}" fill="${button}"/>
        <rect x="154" y="27" width="72" height="${44 + gap}" rx="3" fill="${onBanner}" opacity=".16"/>
        ${[14, 88, 162].map((x) => `<rect x="${x}" y="${88 + gap * 2}" width="64" height="34" rx="3" fill="${soft}"/>
          <rect x="${x + 8}" y="${95 + gap * 2}" width="20" height="4" rx="2" fill="${accent}"/>${lines(x + 8, 104 + gap * 2, [46, 38], ink, ".22")}`).join("")}
        <rect y="${130 + gap * 2}" width="240" height="${20 - gap * 2}" fill="${accent}"/>
        <rect x="85" y="${137 + gap * 2}" width="70" height="3" rx="1.5" fill="${onAccent}" opacity=".85"/>`;
    }

    return `<svg class="design-picture" viewBox="0 0 240 150" preserveAspectRatio="xMidYMid slice" aria-hidden="true" focusable="false"><rect width="240" height="150" fill="${background}"/>${body}</svg>`;
  }

  // --- the builder's drawing code: end ---

  window.IproDesignPicture = { picture, escapeHtml };
})();
