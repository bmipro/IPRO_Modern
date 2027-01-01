// 822 (decision 97): the services a line of work usually offers, as boxes to tick beside "What services do you
// offer?". The answer box stays the one source: a ticked box writes its line there, an unticked one takes it out,
// and a box shows ticked whenever its line is in the answer. Without this script the screen is the answer box alone.
(function () {
  "use strict";

  function clean(text) {
    return String(text || "").replace(/\s+/g, " ").trim().toLowerCase();
  }

  // The same rule as TypicalServices.LineOfWorkFor: the name itself, else the first of the words that starts a word
  // of what was typed, else the longest listed name the typed text holds whole.
  function listFor(data, typed) {
    var lists = data.lists || {}, words = data.words || [];
    var name = clean(typed);
    if (!name) return null;
    if (Object.prototype.hasOwnProperty.call(lists, name)) return { name: name, services: lists[name] };
    var padded = " " + name + " ", best = null;
    for (var i = 0; i < words.length; i++) {
      if (padded.indexOf(" " + words[i][0]) >= 0 && Object.prototype.hasOwnProperty.call(lists, words[i][1])) {
        return { name: words[i][1], services: lists[words[i][1]] };
      }
    }
    Object.keys(lists).forEach(function (key) {
      if (padded.indexOf(" " + key + " ") >= 0 && (best === null || key.length > best.length)) best = key;
    });
    return best === null ? null : { name: best, services: lists[best] };
  }

  function lines(box) {
    return box.value.split(/\r?\n/).map(function (l) { return l.trim(); }).filter(function (l) { return l.length > 0; });
  }

  function has(box, service) {
    var key = clean(service);
    return lines(box).some(function (l) { return clean(l) === key; });
  }

  function setUp(holder, lists) {
    var work = document.getElementById(holder.getAttribute("data-typical-work"));
    var answer = document.getElementById(holder.getAttribute("data-typical-answer"));
    var list = holder.querySelector("[data-typical-list]");
    var note = holder.querySelector("[data-typical-full]");
    if (!work || !answer || !list) return;
    var shownFor = null;
    var max = parseInt(answer.getAttribute("maxlength") || "0", 10);

    function sync() {
      Array.prototype.forEach.call(list.querySelectorAll("input[type=checkbox]"), function (input) {
        input.checked = has(answer, input.value);
      });
    }

    function draw() {
      var found = listFor(lists, work.value);
      if (found === null) { holder.hidden = true; shownFor = null; list.textContent = ""; return; }
      if (found.name !== shownFor) {
        shownFor = found.name;
        list.textContent = "";
        found.services.forEach(function (service, i) {
          var id = holder.id + "-" + i;
          var wrap = document.createElement("div");
          wrap.className = "form-check";
          var input = document.createElement("input");
          input.type = "checkbox"; input.className = "form-check-input"; input.id = id; input.value = service;
          var label = document.createElement("label");
          label.className = "form-check-label"; label.htmlFor = id; label.textContent = service;
          wrap.appendChild(input); wrap.appendChild(label); list.appendChild(wrap);
        });
      }
      holder.hidden = false;
      sync();
    }

    list.addEventListener("change", function (event) {
      var input = event.target;
      if (!input || input.type !== "checkbox") return;
      var kept = lines(answer).filter(function (l) { return clean(l) !== clean(input.value); });
      if (input.checked) kept.push(input.value);
      var text = kept.join("\n");
      if (max > 0 && text.length > max) {
        input.checked = false;
        if (note) note.hidden = false;
        return;
      }
      if (note) note.hidden = true;
      answer.value = text;
    });
    // The owner's local test, 2027-01-01: after a change of the line of work the earlier trade's ticked lines stayed
    // in the answer with no box left to untick them (a salon listing "Leak repairs"). When the line of work settles
    // on a different trade, the lines that are exactly the earlier trade's boxes go; a line the owner typed or
    // reworded stays, and so does one the new trade offers too. Done when the field is left ("change"), never while
    // typing, and never when the new text matches no trade.
    var settled = listFor(lists, work.value);
    function settle() {
      var found = listFor(lists, work.value);
      if (found !== null && settled !== null && found.name !== settled.name) {
        var gone = settled.services.map(clean), stays = found.services.map(clean);
        answer.value = lines(answer).filter(function (l) {
          var key = clean(l);
          return gone.indexOf(key) < 0 || stays.indexOf(key) >= 0;
        }).join("\n");
        if (note) note.hidden = true;
      }
      if (found !== null) settled = found;
      draw();
    }

    answer.addEventListener("input", sync);
    work.addEventListener("input", draw);
    work.addEventListener("change", settle);
    draw();
  }

  function start() {
    var data = document.getElementById("typicalServicesData");
    if (!data) return;
    var lists;
    try { lists = JSON.parse(data.textContent || "{}"); } catch (e) { return; }
    Array.prototype.forEach.call(document.querySelectorAll("[data-typical-work]"), function (holder) { setUp(holder, lists); });
  }

  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", start); else start();
})();
