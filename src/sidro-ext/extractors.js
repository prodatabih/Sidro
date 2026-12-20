// Runs inside the active Gmail or Outlook Web tab (MAIN world).
// Uses verified Gmail download URLs (?view=att&th=...&attid=0&disp=comp&safe=1&zw&cacheCounter=...)
// which do NOT require ik and fetch the complete raw .eml (including all attachments).
// Also collects [download_url] attachment chips and downloads in-page when possible, with background fallback.

async function sidroExtractCurrentEmailInfo() {
  const host = window.location.hostname.toLowerCase();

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

  function safeDecodeName(name) {
    try {
      return decodeURIComponent(name);
    } catch {
      return name;
    }
  }

  function arrayBufferToBase64(buffer) {
    const bytes = new Uint8Array(buffer);
    const chunkSize = 0x8000;
    const parts = [];
    for (let i = 0; i < bytes.length; i += chunkSize) {
      parts.push(String.fromCharCode.apply(null, bytes.subarray(i, i + chunkSize)));
    }
    return btoa(parts.join(''));
  }

  function xhrDownload(url, responseType) {
    return new Promise((resolve) => {
      try {
        const sep = url.includes('?') ? '&' : '?';
        const bustUrl = `${url}${sep}cacheCounter=${Date.now()}_${Math.floor(Math.random() * 10000)}`;
        const xhr = new XMLHttpRequest();
        xhr.open('GET', bustUrl, true);
        xhr.withCredentials = true;
        xhr.responseType = responseType;
        xhr.timeout = 20000;
        xhr.onload = () => {
          if (xhr.status >= 200 && xhr.status < 300 && xhr.response) {
            resolve({
              ok: true,
              status: xhr.status,
              contentType: xhr.getResponseHeader('content-type') || '',
              response: xhr.response
            });
          } else {
            resolve({ ok: false, status: xhr.status });
          }
        };
        xhr.onerror = () => resolve({ ok: false, status: 0 });
        xhr.ontimeout = () => resolve({ ok: false, status: 408 });
        xhr.send();
      } catch {
        resolve({ ok: false, status: -1 });
      }
    });
  }

  // --- GMAIL ---
  if (host === 'mail.google.com') {
    const basePath = window.location.origin + window.location.pathname;
    const debugSteps = [];

    // Locate the currently open/expanded Gmail email container (div.adn[data-legacy-message-id] per gmail.js)
    const expandedAdn = Array.from(
      document.querySelectorAll('div.adn[data-legacy-message-id], div.adn[data-message-id], [data-legacy-message-id]')
    ).filter((el) => el.offsetParent !== null);

    const targetNode = expandedAdn.length > 0 ? expandedAdn[expandedAdn.length - 1] : null;
    const messageContainer = targetNode?.closest('div.adn') || targetNode?.closest('.h7') || document;

    let legacyId = targetNode?.getAttribute('data-legacy-message-id') || '';
    let permMsgIdRaw =
      targetNode?.getAttribute('data-message-id') ||
      messageContainer.querySelector('[data-message-id]')?.getAttribute('data-message-id') ||
      document.querySelector('[data-message-id]')?.getAttribute('data-message-id') ||
      '';
    let permMsgId = permMsgIdRaw.replace(/^#/, '');

    // Collect attachment download URLs from Gmail's attachment chips (div.hq.gt span.aZo[download_url] and any visible [download_url])
    const attachmentLinks = [];
    const seenAttUrls = new Set();

    const scanAttachmentNodes = (root, requireVisible) => {
      const nodes = Array.from(root.querySelectorAll('span.aZo[download_url], [download_url]'))
        .filter((el) => !requireVisible || el.offsetParent !== null || el.getBoundingClientRect().width > 0);
      for (const node of nodes) {
        const raw = node.getAttribute('download_url') || '';
        const firstColon = raw.indexOf(':');
        const httpIdx = raw.indexOf(':http');
        if (firstColon > 0 && httpIdx > firstColon) {
          const mimeType = raw.slice(0, firstColon).trim() || 'application/octet-stream';
          const fileName = safeDecodeName(raw.slice(firstColon + 1, httpIdx)).trim() || 'prilog.bin';
          const url = raw.slice(httpIdx + 1).trim();
          if (url && !seenAttUrls.has(url)) {
            seenAttUrls.add(url);
            attachmentLinks.push({ fileName, mimeType, url });
          }
        }
      }
    };

    scanAttachmentNodes(messageContainer, false);
    if (attachmentLinks.length === 0) {
      scanAttachmentNodes(document, true);
    }

    // Fallback scan for explicit view=att anchors
    if (attachmentLinks.length === 0) {
      const anchors = Array.from(messageContainer.querySelectorAll('a[href*="view=att"]'))
        .filter((el) => el.offsetParent !== null);
      for (const a of anchors) {
        const href = a.getAttribute('href');
        if (!href) continue;
        const absUrl = new URL(href, window.location.href).toString();
        if (seenAttUrls.has(absUrl)) continue;
        seenAttUrls.add(absUrl);
        const name = (a.getAttribute('download') || a.getAttribute('aria-label') || a.textContent || 'prilog.bin').trim();
        attachmentLinks.push({ fileName: name, mimeType: 'application/octet-stream', url: absUrl });
      }
    }

    // Extract ik / th / permmsgid from attachment URLs, window.GLOBALS, or HTML
    let ik = '';
    for (const att of attachmentLinks) {
      try {
        const u = new URL(att.url);
        if (!ik && u.searchParams.get('ik')) ik = u.searchParams.get('ik');
        if (!legacyId && u.searchParams.get('th')) legacyId = u.searchParams.get('th');
        if (!permMsgId && u.searchParams.get('permmsgid')) permMsgId = u.searchParams.get('permmsgid');
      } catch { /* ignore */ }
    }

    if (!ik) {
      try {
        if (typeof window.GM_ID_KEY === 'string' && window.GM_ID_KEY) {
          ik = window.GM_ID_KEY;
        } else if (Array.isArray(window.GLOBALS)) {
          // GLOBALS[9] is typically ik (a 10-char hex string)
          if (typeof window.GLOBALS[9] === 'string' && /^[a-f0-9]{6,20}$/i.test(window.GLOBALS[9])) {
            ik = window.GLOBALS[9];
          }
        }
      } catch { /* ignore */ }
    }

    const subjectEl = document.querySelector('h2.hP');
    if (!legacyId && !permMsgId && !subjectEl) {
      return {
        error: 'Otvori konkretan mail u Gmailu (ne listu inboxa), pa klikni ponovo.'
      };
    }

    // Build verified Gmail raw .eml download URLs (NO ik required! cacheCounter defeats 302 cache bug)
    const emlCandidateUrls = [];
    if (legacyId) {
      emlCandidateUrls.push(`${basePath}?view=att&th=${encodeURIComponent(legacyId)}&attid=0&disp=comp&safe=1&zw`);
      if (ik) {
        emlCandidateUrls.push(`${basePath}?ui=2&ik=${encodeURIComponent(ik)}&view=att&th=${encodeURIComponent(legacyId)}&attid=0&disp=comp&safe=1&zw`);
      }
    }
    if (permMsgId) {
      emlCandidateUrls.push(`${basePath}?view=att&permmsgid=${encodeURIComponent(permMsgId)}&attid=0&disp=comp&safe=1&zw`);
      if (ik) {
        emlCandidateUrls.push(`${basePath}?ik=${encodeURIComponent(ik)}&view=att&permmsgid=${encodeURIComponent(permMsgId)}&attid=0&disp=comp&safe=1&zw`);
      }
    }

    // Layer 1: Try downloading the complete raw .eml right here in the Gmail page with cacheCounter!
    // (Uses exact Gmail page session cookies & Referer; includes ALL attachments + original Message-ID)
    for (const url of emlCandidateUrls) {
      const res = await xhrDownload(url, 'arraybuffer');
      if (res.ok && res.response) {
        const head = new TextDecoder('utf-8', { fatal: false }).decode(res.response.slice(0, 4096));
        if (looksLikeEml(head)) {
          return {
            provider: 'gmail',
            inPageEmlBase64: arrayBufferToBase64(res.response),
            fileName: `${legacyId || 'gmail_poruka'}.eml`,
            sourceUrl: window.location.href,
            sourceApp: 'gmail',
            debug: `inpage-eml(${res.response.byteLength}B)`
          };
        }
        debugSteps.push(`eml-not-rfc822(${res.status})`);
      } else {
        debugSteps.push(`eml-err(${res.status})`);
      }
    }

    // Layer 2: Try downloading individual visible attachments right in-page (with cacheCounter)
    const inPageAttachments = [];
    for (const att of attachmentLinks) {
      const res = await xhrDownload(att.url, 'arraybuffer');
      if (res.ok && res.response && res.response.byteLength > 0) {
        const ct = (res.contentType || att.mimeType || 'application/octet-stream').split(';')[0].trim();
        const isUnexpectedHtml =
          ct === 'text/html' &&
          !att.fileName.toLowerCase().endsWith('.html') &&
          !att.fileName.toLowerCase().endsWith('.htm');
        if (!isUnexpectedHtml) {
          inPageAttachments.push({
            fileName: att.fileName,
            mimeType: ct || att.mimeType,
            base64: arrayBufferToBase64(res.response)
          });
        } else {
          debugSteps.push(`att-html(${att.fileName})`);
        }
      } else {
        debugSteps.push(`att-err(${res.status})`);
      }
    }

    // DOM metadata + pass candidate URLs & attachmentLinks so background.js can also retry CORS-free
    const subject = (subjectEl?.textContent || document.title || '(Bez naslova)').trim();
    const senderEls = Array.from(messageContainer.querySelectorAll('span.gD')).filter((el) => el.offsetParent !== null);
    const senderEl = senderEls.length > 0 ? senderEls[senderEls.length - 1] : document.querySelector('span.gD');
    const senderName = senderEl?.getAttribute('name') || senderEl?.textContent?.trim() || null;
    const senderEmail = senderEl?.getAttribute('email') || null;

    const bodyEls = Array.from(messageContainer.querySelectorAll('.a3s.aiL')).filter((el) => el.offsetParent !== null);
    const bodyEl = bodyEls.length > 0 ? bodyEls[bodyEls.length - 1] : document.querySelector('.a3s');
    const body = (bodyEl?.innerText || '').trim();

    return {
      provider: 'gmail',
      baseUrl: basePath,
      fileName: `${legacyId || 'gmail_poruka'}.eml`,
      emlCandidateUrls,
      attachmentLinks,
      inPageAttachments,
      debug: `id=${legacyId || permMsgId || 'none'} ik=${ik ? 'yes' : 'no'} chips=${attachmentLinks.length} inPageAtt=${inPageAttachments.length} [${debugSteps.join(',')}]`,
      fallbackPayload: {
        title: subject,
        body,
        senderName,
        senderEmail,
        receivedAt: null,
        messageId: legacyId ? `gmail:${legacyId}` : (permMsgId ? `gmail:${permMsgId}` : null),
        sourceUrl: window.location.href,
        sourceApp: 'gmail'
      }
    };
  }

  // --- OUTLOOK WEB ---
  if (
    host.includes('outlook.live.com') ||
    host.includes('outlook.office.com') ||
    host.includes('outlook.office365.com') ||
    host.includes('outlook.cloud.microsoft')
  ) {
    const subjectEl =
      document.querySelector('[data-app-section="ConversationContainer"] [role="heading"]') ||
      document.querySelector('[role="main"] [role="heading"]') ||
      document.querySelector('[data-app-section="ConversationContainer"] span[title]');
    const bodyEl =
      document.querySelector('[aria-label="Message body"]') ||
      document.querySelector('[aria-label="Tijelo poruke"]') ||
      document.querySelector('.UniqueMessageBody') ||
      document.querySelector('[role="document"]');

    if (!subjectEl && !bodyEl) {
      return {
        error: 'Otvori konkretan mail u Outlook Webu, pa klikni ponovo.'
      };
    }

    const title = (subjectEl?.textContent || document.title || '(Bez naslova)').trim();
    const body = (bodyEl?.innerText || '').trim();

    let senderName = null;
    let senderEmail = null;
    const fromCandidate =
      document.querySelector('[aria-label*="From:"], [aria-label*="Od:"]') ||
      document.querySelector('[data-testid="SentReceivedSaved"]')?.parentElement?.querySelector('span[title*="@"]') ||
      document.querySelector('[role="main"] span[title*="@"]');
    const rawFrom = fromCandidate?.getAttribute('title') || fromCandidate?.textContent || '';
    const emailMatch = rawFrom.match(/([a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,})/);
    if (emailMatch) {
      senderEmail = emailMatch[1];
      const namePart = rawFrom.replace(emailMatch[0], '').replace(/[<>()]/g, '').trim();
      if (namePart) senderName = namePart;
    } else if (rawFrom.trim()) {
      senderName = rawFrom.trim();
    }

    const urlIdMatch = window.location.pathname.match(/\/id\/([^/?#]+)/i);
    const deterministicId = urlIdMatch ? `owa:${decodeURIComponent(urlIdMatch[1])}` : null;

    return {
      provider: 'outlook-web',
      baseUrl: window.location.origin + '/',
      fileName: 'outlook_web.eml',
      emlCandidateUrls: [],
      attachmentLinks: [],
      inPageAttachments: [],
      fallbackPayload: {
        title,
        body,
        senderName,
        senderEmail,
        receivedAt: null,
        messageId: deterministicId,
        sourceUrl: window.location.href,
        sourceApp: 'outlook'
      }
    };
  }

  return {
    error: 'Otvori mail u Gmailu (mail.google.com) ili Outlook Webu.'
  };
}
