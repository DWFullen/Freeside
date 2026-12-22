// Signed build manifests (#107, ADR 0014): fetch the unsigned event, sign it with the developer's
// Nostr key through a NIP-07 extension (or any signer, pasted back), and hand it to the server,
// which checks it against the key pinned on the developer's own site. No third-party code.
(() => {
  'use strict';
  const table = document.getElementById('uploads');
  const tokenInput = document.querySelector('input[name="__RequestVerificationToken"]');
  if (!table || !tokenInput) {
    return;
  }

  const progress = document.getElementById('manifest-progress');
  const say = (text) => { progress.textContent = text; };

  async function call(url, options) {
    const response = await fetch(url, {
      credentials: 'same-origin',
      ...options,
      headers: { RequestVerificationToken: tokenInput.value, 'Content-Type': 'application/json' },
    });
    const body = await response.json().catch(() => ({}));
    if (!response.ok) {
      throw new Error(body.error || `The server answered ${response.status}.`);
    }
    return body;
  }

  const template = (id) => call(table.dataset.templateUrl + '&id=' + encodeURIComponent(id), { method: 'GET' });

  async function submit(id, signedJson) {
    const result = await call(table.dataset.manifestUrl + '&id=' + encodeURIComponent(id), { method: 'POST', body: signedJson });
    say(result.state === 'Rejected' ? `Rejected: ${result.rejectReason}` : 'Manifest accepted. The build is verified once its malware scan is clean.');
  }

  table.addEventListener('click', async (event) => {
    const button = event.target.closest('button');
    if (!button) {
      return;
    }
    button.disabled = true;
    try {
      if (button.dataset.sign) {
        if (!window.nostr || typeof window.nostr.signEvent !== 'function') {
          throw new Error('No Nostr extension (NIP-07) found. Use "Sign another way".');
        }
        const unsigned = await template(button.dataset.sign);
        const signed = await window.nostr.signEvent(unsigned);
        await submit(button.dataset.sign, JSON.stringify(signed));
      } else if (button.dataset.showTemplate) {
        const unsigned = await template(button.dataset.showTemplate);
        table.querySelector(`[data-template-for="${button.dataset.showTemplate}"]`).textContent = JSON.stringify(unsigned, null, 2);
      } else if (button.dataset.submit) {
        await submit(button.dataset.submit, table.querySelector(`[data-event-for="${button.dataset.submit}"]`).value.trim());
      }
    } catch (error) {
      say(error.message);
    } finally {
      button.disabled = false;
    }
  });
})();
