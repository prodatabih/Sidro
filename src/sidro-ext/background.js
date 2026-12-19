const DEFAULT_API_URL = 'http://127.0.0.1:5180';

async function getConfig() {
  const data = await chrome.storage.local.get(['apiUrl', 'apiKey']);
  return {
    apiUrl: (data.apiUrl || DEFAULT_API_URL).replace(/\/+$/, ''),
    apiKey: (data.apiKey || '').trim()
  };
}

async function captureFromActiveTab(isPrivate = false) {
  const { apiUrl, apiKey } = await getConfig();
  if (!apiKey) {
    return { ok: false, needsPairing: true, message: 'Ekstenzija još nije povezana sa Sidrom.' };
  }

  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (!tab?.id || !tab.url) {
    return { ok: false, message: 'Nema aktivnog taba.' };
  }

  // Inject extractor into the page's MAIN world so window.GLOBALS[9] (Gmail ik) is readable
  let extracted;
  try {
    await chrome.scripting.executeScript({
      target: { tabId: tab.id },
      files: ['extractors.js'],
      world: 'MAIN'
    });
    const results = await chrome.scripting.executeScript({
      target: { tabId: tab.id },
      func: () => sidroExtractCurrentEmail(),
      world: 'MAIN'
    });
    extracted = results?.[0]?.result;
  } catch (err) {
    return { ok: false, message: `Nije moguće pročitati stranicu: ${err?.message || err}` };
  }

  if (!extracted) {
    return { ok: false, message: 'Nije pronađen otvoren mail.' };
  }
  if (extracted.error) {
    return { ok: false, message: extracted.error };
  }

  try {
    let resp;
    let usedFallback = false;

    if (extracted.kind === 'eml') {
      const form = new FormData();
      const blob = new Blob([extracted.emlText], { type: 'message/rfc822' });
      form.append('file', blob, extracted.fileName || 'gmail.eml');
      form.append('private', isPrivate ? 'true' : 'false');
      form.append('sourceApp', extracted.sourceApp || 'gmail');
      if (extracted.sourceUrl) {
        form.append('sourceUrl', extracted.sourceUrl);
      }

      resp = await fetch(`${apiUrl}/api/ingest/file`, {
        method: 'POST',
        headers: {
          'Authorization': `Bearer ${apiKey}`,
          'X-Sidro-Client': 'ext'
        },
        body: form
      });
    } else {
      usedFallback = true;
      resp = await fetch(`${apiUrl}/api/ingest/email-json`, {
        method: 'POST',
        headers: {
          'Authorization': `Bearer ${apiKey}`,
          'X-Sidro-Client': 'ext',
          'Content-Type': 'application/json'
        },
        body: JSON.stringify({
          ...extracted.payload,
          private: isPrivate
        })
      });
    }

    if (resp.status === 401) {
      return { ok: false, needsPairing: true, message: 'Ključ ekstenzije nije prihvaćen. Ponovo poveži u Postavkama.' };
    }

    const body = await resp.json().catch(() => null);
    if (!resp.ok) {
      return { ok: false, message: body?.message || `Greška Sidro API-ja (${resp.status}).` };
    }

    const attCount = body?.attachmentsAdded || 0;
    const isDup = Boolean(body?.duplicate);
    const isRestored = Boolean(body?.restored);

    let msg;
    if (isDup) {
      msg = 'Već postoji u Sidru.';
    } else if (isRestored) {
      msg = 'Mail vraćen u Sidro.';
    } else {
      const attPart = attCount > 0 ? ` + ${attCount} ${attCount === 1 ? 'prilog' : 'priloga'}` : '';
      const fbPart = usedFallback ? ' (bez priloga)' : '';
      const privPart = isPrivate ? ' [privatno]' : '';
      msg = `Mail učitan${attPart}${fbPart}${privPart}`;
    }

    flashBadge('✓', '#0f766e');
    return { ok: true, message: msg, title: body?.item?.title || '' };
  } catch {
    flashBadge('!', '#dc2626');
    return {
      ok: false,
      message: 'Sidro nije pokrenut na ovom računaru (provjeri da li radi Sidro.Tray.exe).'
    };
  }
}

function flashBadge(text, color) {
  chrome.action.setBadgeText({ text });
  chrome.action.setBadgeBackgroundColor({ color });
  setTimeout(() => chrome.action.setBadgeText({ text: '' }), 3000);
}

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg?.type === 'CAPTURE_MAIL') {
    captureFromActiveTab(Boolean(msg.isPrivate)).then(sendResponse);
    return true;
  }
  if (msg?.type === 'TEST_CONNECTION') {
    const apiUrl = (msg.apiUrl || DEFAULT_API_URL).replace(/\/+$/, '');
    const apiKey = (msg.apiKey || '').trim();
    fetch(`${apiUrl}/api/auth/me`, {
      headers: {
        'Authorization': `Bearer ${apiKey}`,
        'X-Sidro-Client': 'ext'
      }
    })
      .then((r) => sendResponse({ ok: r.ok, status: r.status }))
      .catch(() => sendResponse({ ok: false, status: 0 }));
    return true;
  }
});

chrome.commands.onCommand.addListener((command) => {
  if (command === 'capture-mail') {
    void captureFromActiveTab(false);
  }
});
