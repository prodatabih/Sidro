const DEFAULT_API_URL = 'http://127.0.0.1:5180';

async function getConfig() {
  const data = await chrome.storage.local.get(['apiUrl', 'apiKey']);
  return {
    apiUrl: (data.apiUrl || DEFAULT_API_URL).replace(/\/+$/, ''),
    apiKey: (data.apiKey || '').trim()
  };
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

function extractShowOriginalLinksOrPre(html, baseUrl) {
  // Service workers don't have DOMParser, so parse download href / raw_message_text cleanly via regex
  const links = [];
  const hrefRe = /href=["']([^"']*(?:disp=comp|attid=0|download=1|view=att)[^"']*)["']/gi;
  let m;
  while ((m = hrefRe.exec(html)) !== null) {
    const rawHref = m[1].replace(/&amp;/g, '&');
    try {
      links.push(new URL(rawHref, baseUrl).toString());
    } catch { /* ignore */ }
  }

  // Extract <pre ... id="raw_message_text">...</pre> if present
  let preText = null;
  const preMatch = html.match(/<pre[^>]*class=["'][^"']*raw_message_text[^"']*["'][^>]*>([\s\S]*?)<\/pre>/i)
    || html.match(/<pre[^>]*id=["']raw_message_text["'][^>]*>([\s\S]*?)<\/pre>/i);
  if (preMatch) {
    preText = preMatch[1]
      .replace(/&lt;/g, '<')
      .replace(/&gt;/g, '>')
      .replace(/&quot;/g, '"')
      .replace(/&#39;/g, "'")
      .replace(/&amp;/g, '&');
  }

  return { links, preText };
}

async function tryDownloadRawEmlInBackground(candidateUrls, baseUrl) {
  for (const url of candidateUrls) {
    try {
      const resp = await fetch(url, { credentials: 'include', redirect: 'follow' });
      if (!resp.ok) continue;

      const bytes = await resp.arrayBuffer();
      const headPreview = new TextDecoder('utf-8', { fatal: false }).decode(bytes.slice(0, 4096));

      if (looksLikeEml(headPreview)) {
        return new Blob([bytes], { type: 'message/rfc822' });
      }

      // Gmail "Show original" HTML wrapper -> follow embedded download link or read <pre>
      const fullHtml = new TextDecoder('utf-8', { fatal: false }).decode(bytes);
      const { links, preText } = extractShowOriginalLinksOrPre(fullHtml, baseUrl);

      for (const dlUrl of links) {
        try {
          const dlResp = await fetch(dlUrl, { credentials: 'include', redirect: 'follow' });
          if (!dlResp.ok) continue;
          const dlBytes = await dlResp.arrayBuffer();
          const dlHead = new TextDecoder('utf-8', { fatal: false }).decode(dlBytes.slice(0, 4096));
          if (looksLikeEml(dlHead)) {
            return new Blob([dlBytes], { type: 'message/rfc822' });
          }
        } catch { /* try next */ }
      }

      if (preText && looksLikeEml(preText)) {
        return new Blob([preText], { type: 'message/rfc822' });
      }
    } catch {
      // Try next candidate URL
    }
  }
  return null;
}

async function downloadDirectAttachments(attachmentLinks) {
  const downloaded = [];
  for (const att of attachmentLinks || []) {
    try {
      const resp = await fetch(att.url, { credentials: 'include', redirect: 'follow' });
      if (!resp.ok) continue;
      const contentType = (resp.headers.get('content-type') || att.mimeType || 'application/octet-stream').split(';')[0].trim();
      // Skip if Gmail returned a login/error HTML page instead of the actual file
      if (contentType === 'text/html' && !att.fileName.toLowerCase().endsWith('.html') && !att.fileName.toLowerCase().endsWith('.htm')) {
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
      // Skip unreadable attachment and continue with others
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

    // 1. Primary path: fetch raw .eml (with ALL attachments & original Message-ID) directly from background worker (CORS-free!)
    const rawEmlBlob = info.emlCandidateUrls?.length
      ? await tryDownloadRawEmlInBackground(info.emlCandidateUrls, info.baseUrl)
      : null;

    if (rawEmlBlob) {
      const form = new FormData();
      form.append('file', rawEmlBlob, info.fileName || 'gmail.eml');
      form.append('private', isPrivate ? 'true' : 'false');
      form.append('sourceApp', info.fallbackPayload?.sourceApp || 'gmail');
      if (info.fallbackPayload?.sourceUrl) {
        form.append('sourceUrl', info.fallbackPayload.sourceUrl);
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
      // 2. Fallback path: download any visible Gmail attachments directly + upload together as multipart
      usedFallback = true;
      const directAttachments = await downloadDirectAttachments(info.attachmentLinks);

      if (directAttachments.length > 0) {
        const form = new FormData();
        form.append('metadata', JSON.stringify({
          ...info.fallbackPayload,
          private: isPrivate
        }));
        for (const att of directAttachments) {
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

    const attCount = body?.attachmentsAdded ?? body?.item?.attachments?.length ?? 0;
    const isDup = Boolean(body?.duplicate);
    const isRestored = Boolean(body?.restored);

    let msg;
    if (isDup && attCount === 0) {
      msg = 'Već postoji u Sidru.';
    } else if (isDup && attCount > 0) {
      msg = `Dodano ${attCount} ${attCount === 1 ? 'prilog' : 'priloga'} na postojeći mail`;
    } else if (isRestored) {
      msg = 'Mail vraćen u Sidro.';
    } else {
      const attPart = attCount > 0 ? ` + ${attCount} ${attCount === 1 ? 'prilog' : 'priloga'}` : '';
      const fbPart = usedFallback && attCount === 0 && (info.attachmentLinks?.length || 0) > 0 ? ' (prilozi nedostupni)' : '';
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
