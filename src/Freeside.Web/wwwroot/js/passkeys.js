// Passkey ceremonies for forms marked data-passkey="create" or data-passkey="get".
// Self-hosted, no inline script (the CSP is script-src 'self'). The flow:
//   1. POST to data-options-url (with the form's antiforgery token) for the WebAuthn options;
//   2. navigator.credentials.create() or .get();
//   3. put the credential's JSON in the form's CredentialJson field and submit the form.
// The server checks everything; this script only carries data between the server and the browser.
(() => {
  'use strict';

  const supported = typeof window.PublicKeyCredential === 'function'
    && typeof window.PublicKeyCredential.parseCreationOptionsFromJSON === 'function'
    && typeof window.PublicKeyCredential.parseRequestOptionsFromJSON === 'function';

  for (const form of document.querySelectorAll('form[data-passkey]')) {
    const error = form.querySelector('[data-passkey-error]');
    const button = form.querySelector('button');
    const show = (message) => {
      if (error) {
        error.textContent = message;
        error.hidden = false;
      }
    };

    if (!supported) {
      show("This browser doesn't support passkeys.");
      if (button) {
        button.disabled = true;
      }
      continue;
    }

    form.addEventListener('submit', async (event) => {
      event.preventDefault();
      if (button) {
        button.disabled = true;
      }

      try {
        const token = form.querySelector('input[name="__RequestVerificationToken"]').value;
        const response = await fetch(form.dataset.optionsUrl, {
          method: 'POST',
          headers: { RequestVerificationToken: token },
          credentials: 'same-origin',
        });
        if (!response.ok) {
          throw new Error(response.status === 429
            ? 'Too many attempts. Wait a few minutes and try again.'
            : 'Could not start. Reload the page and try again.');
        }

        const options = await response.json();
        const credential = form.dataset.passkey === 'create'
          ? await navigator.credentials.create({ publicKey: PublicKeyCredential.parseCreationOptionsFromJSON(options) })
          : await navigator.credentials.get({ publicKey: PublicKeyCredential.parseRequestOptionsFromJSON(options) });

        form.querySelector('input[name="CredentialJson"]').value = JSON.stringify(credential);
        form.submit();
      } catch (e) {
        show(e && e.name === 'NotAllowedError'
          ? 'The passkey request was cancelled or timed out.'
          : (e && e.message) || 'Something went wrong.');
        if (button) {
          button.disabled = false;
        }
      }
    });
  }
})();
