// Build uploads (#104): send the file in fixed-size blocks straight to quarantine with the
// write-only grant from the server, resume from the blocks already there, then ask the server to
// commit. No third-party code.
(() => {
  'use strict';
  const form = document.getElementById('upload-form');
  if (!form) {
    return;
  }

  const progress = document.getElementById('upload-progress');
  const bar = document.getElementById('upload-bar');
  const token = form.querySelector('input[name="__RequestVerificationToken"]').value;

  const say = (text) => { progress.textContent = text; };

  async function call(url, options) {
    const response = await fetch(url, {
      credentials: 'same-origin',
      ...options,
      headers: { RequestVerificationToken: token, 'Content-Type': 'application/json', ...(options && options.headers) },
    });
    const body = await response.json().catch(() => ({}));
    if (!response.ok) {
      throw new Error(body.error || `The server answered ${response.status}.`);
    }
    return body;
  }

  // Block IDs as the server expects: base64 of "blk-000000".
  const blockId = (index) => btoa('blk-' + String(index).padStart(6, '0'));

  const blockUrl = (url, id) => url + (url.includes('?') ? '&' : '?') + 'comp=block&blockid=' + encodeURIComponent(id);

  async function putBlock(status, index, file) {
    const start = index * status.blockSize;
    const chunk = file.slice(start, Math.min(start + status.blockSize, file.size));
    for (let attempt = 1; ; attempt++) {
      // Refresh the grant a minute before it runs out.
      if (Date.parse(status.expiresAt) - Date.now() < 60_000) {
        Object.assign(status, await call(form.dataset.statusUrl + '&id=' + status.id, { method: 'GET' }));
      }
      try {
        const response = await fetch(blockUrl(status.url, blockId(index)), {
          method: 'PUT',
          body: chunk,
          headers: { 'x-ms-version': '2021-08-06' },
          credentials: 'omit',
          referrerPolicy: 'no-referrer',
        });
        if (response.ok) {
          return;
        }
        if (attempt >= 4) {
          throw new Error(`Block ${index} failed with ${response.status}.`);
        }
      } catch (error) {
        if (attempt >= 4) {
          throw error;
        }
      }
      await new Promise((resolve) => setTimeout(resolve, 1000 * 2 ** attempt));
    }
  }

  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    const file = form.File.files[0];
    if (!file) {
      return;
    }
    const resumeKey = `freeside-upload:${form.TitleId.value}:${form.Os.value}:${form.Version.value}:${file.name}:${file.size}:${file.lastModified}`;
    form.querySelector('button').disabled = true;
    bar.hidden = false;
    try {
      let status = null;
      const saved = localStorage.getItem(resumeKey);
      if (saved) {
        status = await call(form.dataset.statusUrl + '&id=' + encodeURIComponent(saved), { method: 'GET' }).catch(() => null);
        if (status && status.state !== 'Pending') {
          status = null;
        }
      }
      if (!status) {
        status = await call(form.dataset.startUrl, {
          method: 'POST',
          body: JSON.stringify({ titleId: form.TitleId.value, os: form.Os.value, version: form.Version.value, fileName: file.name, size: file.size }),
        });
        localStorage.setItem(resumeKey, status.id);
      }

      const done = new Set(status.uploadedBlocks);
      for (let index = 0; index < status.blockCount; index++) {
        if (!done.has(blockId(index))) {
          await putBlock(status, index, file);
        }
        bar.value = Math.round(((index + 1) / status.blockCount) * 100);
        say(`Uploaded ${index + 1} of ${status.blockCount} blocks.`);
      }

      const result = await call(form.dataset.completeUrl + '&id=' + status.id, { method: 'POST' });
      localStorage.removeItem(resumeKey);
      say(result.state === 'Rejected' ? `Rejected: ${result.rejectReason}` : 'Uploaded. It is being checked; this page shows the result.');
    } catch (error) {
      say(`${error.message} Choose the same file again to resume.`);
    } finally {
      form.querySelector('button').disabled = false;
    }
  });
})();
