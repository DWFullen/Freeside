// Checkout status (#91): polls /checkout/status, counts down to the rail's expiry, and offers
// WebLN when the browser has a wallet. No third-party code; the page works without it.
(() => {
  "use strict";
  const status = document.getElementById("checkout-status");
  if (!status) {
    return;
  }

  const expiry = document.getElementById("checkout-expiry");
  if (expiry) {
    const expiresAt = Date.parse(expiry.dataset.expiresAt);
    const tick = () => {
      const left = Math.max(0, Math.floor((expiresAt - Date.now()) / 1000));
      expiry.textContent = `${Math.floor(left / 60)}:${String(left % 60).padStart(2, "0")}`;
    };
    tick();
    setInterval(tick, 1000);
  }

  let state = status.dataset.state;
  const poll = async () => {
    try {
      const response = await fetch(status.dataset.statusUrl, { credentials: "same-origin", cache: "no-store" });
      if (response.ok) {
        const body = await response.json();
        if (body.state !== state || body.text !== status.textContent) {
          state = body.state;
          status.dataset.state = state;
          status.textContent = body.text;
          if (body.final) {
            // Show the final page (library link, no QR).
            window.location.reload();
            return;
          }
        }
      }
    } catch {
      // Network blip: try again on the next tick.
    }

    setTimeout(poll, 3000);
  };
  setTimeout(poll, 3000);

  const webln = document.getElementById("webln-pay");
  if (webln && window.webln) {
    webln.hidden = false;
    webln.addEventListener("click", async () => {
      webln.disabled = true;
      try {
        await window.webln.enable();
        await window.webln.sendPayment(webln.dataset.invoice);
      } catch {
        webln.disabled = false;
      }
    });
  }
})();
