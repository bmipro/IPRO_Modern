// 683 (audit 2026-11-26, W05-03): the page of a send that is under way updates itself.
//
// "Send now" answers at once and the mailing happens in the background, so the result is not known when the page is
// drawn. A page that lists sends marks its container with data-send-progress-url (a small status address on its own
// controller) and each send that is under way with data-send-progress="<id>". While any is under way this asks the
// address every few seconds, writes the answer (sent, failed, still to go) into the send's line, and draws the page
// again when one finishes, so the final result is the server's own. A page with nothing under way asks nothing.
(function () {
    'use strict';
    var box = document.querySelector('[data-send-progress-url]');
    if (!box || !window.fetch) return;
    var url = box.getAttribute('data-send-progress-url');
    var watched = {};
    var asked = 0;
    var failures = 0;
    var mostRequests = 360;   // half an hour at five seconds; after that the page is simply reloaded by hand

    var lines = document.querySelectorAll('[data-send-progress]');
    for (var i = 0; i < lines.length; i++) watched[lines[i].getAttribute('data-send-progress')] = true;
    if (lines.length === 0) return;

    function write(id, text) {
        var found = document.querySelectorAll('[data-send-progress="' + id + '"]');
        for (var j = 0; j < found.length; j++) found[j].textContent = text;
    }

    function ask() {
        asked++;
        fetch(url, { credentials: 'same-origin', headers: { 'Accept': 'application/json' } })
            .then(function (response) {
                if (!response.ok) throw new Error('status ' + response.status);
                return response.json();
            })
            .then(function (data) {
                failures = 0;
                var stillGoing = false;
                var finished = false;
                var sends = (data && data.sends) || [];
                for (var k = 0; k < sends.length; k++) {
                    var send = sends[k];
                    var id = String(send.id);
                    if (send.state === 'waiting') {
                        stillGoing = true;
                        watched[id] = true;
                        write(id, send.text);
                    } else if (watched[id]) {
                        finished = true;
                    }
                }
                if (finished) { window.location.reload(); return; }
                if (stillGoing && asked < mostRequests) window.setTimeout(ask, 5000);
            })
            .catch(function () {
                // Signed out, or the server is busy: a few more tries, further apart, then stop quietly.
                failures++;
                if (failures < 5 && asked < mostRequests) window.setTimeout(ask, 15000);
            });
    }

    window.setTimeout(ask, 3000);
})();
