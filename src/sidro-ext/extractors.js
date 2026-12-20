// Runs inside the active Gmail or Outlook Web tab (MAIN world).
// Extracts message identifiers, candidate raw .eml URLs, DOM metadata, and direct attachment download URLs.
// Actual network fetches happen in background.js (CORS-exempt via host_permissions) so cross-origin
// redirects to mail-attachment.googleusercontent.com succeed reliably with user cookies.

function sidroExtractCurrentEmailInfo() {
  const host = window.location.hostname.toLowerCase();

  // --- GMAIL ---
  if (host === 'mail.google.com') {
    const accountMatch = window.location.pathname.match(/\/mail\/u\/(\d+)/);
    const accountIdx = accountMatch ? accountMatch[1] : '0';

    // Locate the currently open/expanded message container in the Gmail thread
    const expandedMsgNodes = Array.from(document.querySelectorAll('.h7 [data-legacy-message-id], [data-legacy-message-id]'))
      .filter((el) => el.offsetParent !== null);
    const targetNode = expandedMsgNodes.length > 0 ? expandedMsgNodes[expandedMsgNodes.length - 1] : null;
    const messageContainer = targetNode?.closest('.h7') || targetNode?.closest('.adn') || document;

    let legacyId = targetNode?.getAttribute('data-legacy-message-id') || '';
    let permMsgIdRaw =
      targetNode?.getAttribute('data-message-id') ||
      document.querySelector('[data-message-id]')?.getAttribute('data-message-id') ||
      '';
    let permMsgId = permMsgIdRaw.replace(/^#/, '');

    // Collect direct attachment download URLs from Gmail's [download_url] chips ("mime:filename:url")
    const attachmentLinks = [];
    const seenAttUrls = new Set();
    const dlNodes = Array.from(messageContainer.querySelectorAll('[download_url]'));
    for (const node of dlNodes) {
      const raw = node.getAttribute('download_url') || '';
      const firstColon = raw.indexOf(':');
      const httpIdx = raw.indexOf(':http');
      if (firstColon > 0 && httpIdx > firstColon) {
        const mimeType = raw.slice(0, firstColon).trim() || 'application/octet-stream';
        const fileName = decodeURIComponent(raw.slice(firstColon + 1, httpIdx)).trim() || 'prilog.bin';
        const url = raw.slice(httpIdx + 1).trim();
        if (url && !seenAttUrls.has(url)) {
          seenAttUrls.add(url);
          attachmentLinks.push({ fileName, mimeType, url });
        }
      }
    }

    // Also scan explicit attachment download anchors if [download_url] wasn't populated
    if (attachmentLinks.length === 0) {
      const anchors = Array.from(messageContainer.querySelectorAll('a[href*="view=att"]'));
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

    // Extract ik token (and fallback th/permmsgid) from attachment URLs, globals, or page HTML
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
        } else if (Array.isArray(window.GLOBALS) && typeof window.GLOBALS[9] === 'string') {
          ik = window.GLOBALS[9];
        }
      } catch { /* ignore */ }
    }

    if (!ik) {
      const html = document.documentElement.innerHTML;
      const m1 = html.match(/"ik"\s*:\s*"([a-f0-9]{6,20})"/i);
      const m2 = html.match(/[?&]ik=([a-f0-9]{6,20})/i);
      const m3 = html.match(/var\s+GLOBALS\s*=\s*\[(?:[^,\]]*,){9}\s*"([a-f0-9]{6,20})"/i);
      ik = (m1 && m1[1]) || (m2 && m2[1]) || (m3 && m3[1]) || '';
    }

    const subjectEl = document.querySelector('h2.hP');
    if (!legacyId && !permMsgId && !subjectEl) {
      return {
        error: 'Otvori konkretan mail u Gmailu (ne listu inboxa), pa klikni ponovo.'
      };
    }

    // Build candidate Gmail raw .eml download URLs (background.js will fetch these CORS-free)
    const base = `https://mail.google.com/mail/u/${accountIdx}/`;
    const emlCandidateUrls = [];
    if (ik && legacyId) {
      emlCandidateUrls.push(`${base}?ui=2&ik=${encodeURIComponent(ik)}&view=att&th=${encodeURIComponent(legacyId)}&attid=0&disp=comp&safe=1&zw`);
    }
    if (ik && permMsgId) {
      emlCandidateUrls.push(`${base}?ik=${encodeURIComponent(ik)}&view=att&permmsgid=${encodeURIComponent(permMsgId)}&attid=0&disp=comp&safe=1&zw`);
      emlCandidateUrls.push(`${base}?ik=${encodeURIComponent(ik)}&view=om&permmsgid=${encodeURIComponent(permMsgId)}`);
    }
    if (ik && legacyId) {
      emlCandidateUrls.push(`${base}?ui=2&ik=${encodeURIComponent(ik)}&view=om&th=${encodeURIComponent(legacyId)}`);
    }

    // DOM metadata fallback (paired with attachmentLinks so attachments STILL transfer even if raw .eml fails)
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
      baseUrl: base,
      fileName: `${legacyId || 'gmail_poruka'}.eml`,
      emlCandidateUrls,
      attachmentLinks,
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
