// 810 (decision 84): step 3 of the guided set-up. While the pages are being written the screen asks, every three
// seconds, whether they are ready, and moves on by itself; the adviser never has to refresh.
(function () {
  "use strict";
  var box = document.getElementById("setupWriting");
  if (!box) return;
  var tries = 0;
  function ask() {
    tries += 1;
    fetch(box.dataset.status, { credentials: "same-origin", headers: { "Accept": "application/json" } })
      .then(function (r) { return r.ok ? r.json() : { writing: true }; })
      .then(function (answer) {
        if (!answer.writing || tries > 120) { window.location.reload(); return; }
        window.setTimeout(ask, 3000);
      })
      .catch(function () { window.setTimeout(ask, 5000); });
  }
  window.setTimeout(ask, 3000);
})();
