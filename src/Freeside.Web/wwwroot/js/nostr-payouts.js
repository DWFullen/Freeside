// Payout setup with a NIP-07 browser signer (#76, #88; payments.md §3.3). Self-hosted, no inline
// script (the CSP is script-src 'self'). The secret key stays in the extension: this script
// asks it for the public key and for a signature over the event the server prepared, and the
// server checks everything again. Without an extension, paste a signed event instead.
(() => {
  'use strict';

  const nostr = () => (typeof window.nostr === 'object' && window.nostr) || null;

  // The payload's salt comes from this browser, so the server never picks it (payments.md §3.1).
  for (const form of document.querySelectorAll('form[data-nostr-salt]')) {
    const salt = form.querySelector('input[name="Salt"]');
    const bytes = new Uint8Array(32);
    window.crypto.getRandomValues(bytes);
    salt.value = Array.from(bytes, (b) => b.toString(16).padStart(2, '0')).join('');
  }

  for (const button of document.querySelectorAll('[data-nostr-getkey]')) {
    button.hidden = !nostr();
    button.addEventListener('click', async () => {
      try {
        button.form.querySelector('input[name="PubKey"]').value = await nostr().getPublicKey();
      } catch {
        // The extension refused; the field stays as it was.
      }
    });
  }

  for (const link of document.querySelectorAll('a[data-nostr-download]')) {
    const payload = document.querySelector('form[data-nostr-sign] input[name="PayloadJson"]');
    if (payload) {
      link.href = URL.createObjectURL(new Blob([payload.value], { type: 'application/json' }));
    }
  }

  for (const form of document.querySelectorAll('form[data-nostr-sign]')) {
    const button = form.querySelector('[data-nostr-signbutton]');
    const error = form.querySelector('[data-nostr-error]');
    button.hidden = !nostr();
    button.addEventListener('click', async () => {
      error.hidden = true;
      try {
        const signed = await nostr().signEvent(JSON.parse(form.dataset.unsigned));
        form.querySelector('textarea[name="EventJson"]').value = JSON.stringify(signed);
        form.submit();
      } catch (e) {
        error.textContent = 'Your extension did not sign: ' + (e && e.message ? e.message : 'refused');
        error.hidden = false;
      }
    });
  }
})();
