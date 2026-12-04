document.addEventListener('DOMContentLoaded', function () {
    // Auto-dismiss success alerts after 5 seconds
    // 683 (audit 2026-11-26, W10-10): only a success message closes by itself; an error or a warning stays until
    // its close button is pressed, so a failed send is not lost while the adviser looks elsewhere.
    setTimeout(function () {
        document.querySelectorAll('.alert-dismissible.alert-success').forEach(function (el) {
            var bsAlert = new bootstrap.Alert(el);
            bsAlert.close();
        });
    }, 5000);

    // Confirm delete dialogs
    document.querySelectorAll('[data-confirm]').forEach(function (el) {
        el.addEventListener('click', function (e) {
            if (!confirm(this.dataset.confirm)) e.preventDefault();
        });
    });
});
