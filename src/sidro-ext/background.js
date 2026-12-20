const DEFAULT_API_URL = 'http://127.0.0.1:5180';

async function getConfig() {
  const data = await chrome.storage.local.get(['apiUrl', 'apiKey']);
  return {
    apiUrl: (data.apiUrl || DEFAULT_API_URL).replace(/\/+$/, ''),
    apiKey: (data.apiKey || '').trim()
  };
}

function base64ToBlob(base64, mimeType) {
  const binary = atob(base64);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) {
    bytes[i] = binary.charCodeAt(i);
  }
  return new Blob([bytes], { type: mimeType || 'application/octet-stream' });
}

function looksLikeEml(text) {
  if (!text || text.length < 40) return false;
  const head = text.slice(0, 2500).toLowerCase();
  if (head.includes('<!doctype html') || head.includes('<html')) return false;
  let matches = 0;
  for (const h of [
    'delivered-to:', 'received:', 'return-path:', 'from:', 'subject:',
    'date:', 'message-id:', 'mime-version:', 'content-type:'
  ]) {
    if (head.includes(h)) matches++;
  }
  return matches >= 2;
}

async function tryDownloadRawEmlInBackground(candidateUrls) {
  for (const rawUrl of candidateUrls || []) {
    try {
      const sep = rawUrl.includes('?') ? '&' : '?';
      const url = `${rawUrl}${sep}cacheCounter=${Date.now()}_${Math.floor(Math.random() * 10000)}`;
      const resp = await fetch(url, { credentials: 'include', redirect: 'follow' });
      if (!resp.ok) continue;

      const bytes = await resp.arrayBuffer();
      const headPreview = new TextDecoder('utf-8', { fatal: false }).decode(bytes.slice(0, 4096));
      if (looksLikeEml(headPreview)) {
        return new Blob([bytes], { type: 'message/rfc822' });
      }
    } catch {
      // Try next URL
    }
  }
  return null;
}

async function downloadDirectAttachmentsInBackground(attachmentLinks) {
  const downloaded = [];
  for (const att of attachmentLinks || []) {
    try {
      const sep = att.url.includes('?') ? '&' : '?';
      const url = `${att.url}${sep}cacheCounter=${Date.now()}_${Math.floor(Math.random() * 10000)}`;
      const resp = await fetch(url, { credentials: 'include', redirect: 'follow' });
      if (!resp.ok) continue;
      const contentType = (resp.headers.get('content-type') || att.mimeType || 'application/octet-stream').split(';')[0].trim();
      if (
        contentType === 'text/html' &&
        !att.fileName.toLowerCase().endsWith('.html') &&
        !att.fileName.toLowerCase().endsWith('.htm')
      ) {
        continue;
      }
      const bytes = await resp.arrayBuffer();
      if (bytes.byteLength === 0) continue;
      downloaded.push({
        fileName: att.fileName,
        mimeType: contentType || att.mimeType || 'application/octet-stream',
        blob: new Blob([bytes], { type: contentType || 'application/octet-stream' })
      });
    } catch {
      // Continue with remaining attachments
    }
  }
  return downloaded;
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

  let info;
  try {
    await chrome.scripting.executeScript({
      target: { tabId: tab.id },
      files: ['extractors.js'],
      world: 'MAIN'
    });
    const results = await chrome.scripting.executeScript({
      target: { tabId: tab.id },
      func: () => sidroExtractCurrentEmailInfo(),
      world: 'MAIN'
    });
    info = results?.[0]?.result;
  } catch (err) {
    return { ok: false, message: `Nije moguće pročitati stranicu: ${err?.message || err}` };
  }

  if (!info) {
    return { ok: false, message: 'Nije pronađen otvoren mail.' };
  }
  if (info.error) {
    return { ok: false, message: info.error };
  }

  try {
    let resp;
    let usedFallback = false;

    // 1. Primary path: raw .eml (either downloaded in-page with cacheCounter OR via background worker)
    let rawEmlBlob = info.inPageEmlBase64
      ? base64ToBlob(info.inPageEmlBase64, 'message/rfc822')
      : null;

    if (!rawEmlBlob && info.emlCandidateUrls?.length) {
      rawEmlBlob = await tryDownloadRawEmlInBackground(info.emlCandidateUrls);
    }

    if (rawEmlBlob) {
      const form = new FormData();
      form.append('file', rawEmlBlob, info.fileName || 'gmail.eml');
      form.append('private', isPrivate ? 'true' : 'false');
      form.append('sourceApp', info.sourceApp || info.fallbackPayload?.sourceApp || 'gmail');
      const srcUrl = info.sourceUrl || info.fallbackPayload?.sourceUrl;
      if (srcUrl) {
        form.append('sourceUrl', srcUrl);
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
      // 2. Attachment-preserving bundle fallback (prefer in-page downloaded attachments, else background fetch)
      usedFallback = true;
      let attachments = (info.inPageAttachments || []).map((a) => ({
        fileName: a.fileName,
        mimeType: a.mimeType,
        blob: base64ToBlob(a.base64, a.mimeType)
      }));

      if (attachments.length === 0 && info.attachmentLinks?.length) {
        attachments = await downloadDirectAttachmentsInBackground(info.attachmentLinks);
      }

      if (attachments.length > 0) {
        const form = new FormData();
        form.append('metadata', JSON.stringify({
          ...info.fallbackPayload,
          private: isPrivate
        }));
        for (const att of attachments) {
          form.append('attachments', att.blob, att.fileName);
        }

        resp = await fetch(`${apiUrl}/api/ingest/email-bundle`, {
          method: 'POST',
          headers: {
            'Authorization': `Bearer ${apiKey}`,
            'X-Sidro-Client': 'ext'
          },
          body: form
        });
      } else {
        resp = await fetch(`${apiUrl}/api/ingest/email-json`, {
          method: 'POST',
          headers: {
            'Authorization': `Bearer ${apiKey}`,
            'X-Sidro-Client': 'ext',
            'Content-Type': 'application/json'
          },
          body: JSON.stringify({
            ...info.fallbackPayload,
            private: isPrivate
          })
        });
      }
    }

    if (resp.status === 401) {
      return { ok: false, needsPairing: true, message: 'Ključ ekstenzije nije prihvaćen. Ponovo poveži u Postavkama.' };
    }

    const body = await resp.json().catch(() => null);
    if (!resp.ok) {
      return { ok: false, message: body?.message || `Greška Sidro API-ja (${resp.status}).` };
    }

    const attAdded = body?.attachmentsAdded ?? 0;
    const totalAtt = body?.item?.attachments?.length ?? attAdded;
    const isDup = Boolean(body?.duplicate);
    const isRestored = Boolean(body?.restored);
    const attWord = totalAtt === 1 ? 'prilog' : 'priloga';
    const attAddedWord = attAdded === 1 ? 'prilog' : 'priloga';

    let msg;
    if (isDup && attAdded === 0) {
      msg = totalAtt > 0 ? `Već postoji u Sidru (${totalAtt} ${attWord}).` : 'Već postoji u Sidru (0 priloga).';
    } else if (isDup && attAdded > 0) {
      msg = `Dodano ${attAdded} ${attAddedWord} na postojeći mail`;
    } else if (isRestored) {
      msg = totalAtt > 0 ? `Mail vraćen u Sidro (+ ${totalAtt} ${attWord})` : 'Mail vraćen u Sidro (0 priloga)';
    } else {
      const attPart = totalAtt > 0 ? ` + ${totalAtt} ${attWord}` : '';
      const privPart = isPrivate ? ' [privatno]' : '';
      msg = `Mail učitan${attPart}${privPart}`;
    }

    if (totalAtt === 0 && info.debug) {
      msg += ` [${info.debug}]`;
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
