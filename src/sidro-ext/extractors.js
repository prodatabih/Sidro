// Runs inside the active Gmail or Outlook Web tab to extract the raw .eml (with attachments)
// or fall back cleanly to structured DOM metadata per Sidro v3 specification.

async function sidroExtractCurrentEmail() {
  const host = window.location.hostname.toLowerCase();

  function looksLikeEml(text) {
    if (!text || text.length < 40) return false;
    const head = text.slice(0, 2000).toLowerCase();
    if (head.includes('<!doctype html') || head.includes('<html')) return false;
    let matches = 0;
    for (const h of ['delivered-to:', 'received:', 'return-path:', 'from:', 'subject:', 'date:', 'message-id:', 'mime-version:', 'content-type:']) {
      if (head.includes(h)) matches++;
    }
    return matches >= 2;
  }

  function extractRawFromShowOriginalHtml(html) {
    try {
      const parser = new DOMParser();
      const doc = parser.parseFromString(html, 'text/html');

      // 1. Check if Gmail Show Original page provides a direct download anchor
      const dlLink =
        doc.querySelector('a[href*="download=1"]') ||
        doc.querySelector('a[href*="view=att"][href*="disp=comp"]') ||
        doc.querySelector('a[download]');
      if (dlLink) {
        const href = dlLink.getAttribute('href');
        if (href) {
          return { downloadUrl: new URL(href, window.location.origin + window.location.pathname).toString() };
        }
      }

      // 2. Otherwise read the raw RFC-5322 text from <pre>
      const pre =
        doc.querySelector('#raw_message_text') ||
        doc.querySelector('pre.raw_message_text') ||
        doc.querySelector('pre');
      if (pre && pre.textContent && looksLikeEml(pre.textContent)) {
        return { emlText: pre.textContent };
      }
    } catch {
      // Ignore parse failures
    }
    return null;
  }

  async function tryFetchEml(url) {
    try {
      const resp = await fetch(url, { credentials: 'include' });
      if (!resp.ok) return null;
      const text = await resp.text();
      if (looksLikeEml(text)) {
        return text;
      }
      const parsed = extractRawFromShowOriginalHtml(text);
      if (parsed?.emlText) {
        return parsed.emlText;
      }
      if (parsed?.downloadUrl) {
        const dlResp = await fetch(parsed.downloadUrl, { credentials: 'include' });
        if (dlResp.ok) {
          const dlText = await dlResp.text();
          if (looksLikeEml(dlText)) return dlText;
        }
      }
    } catch {
      // Fall through to next strategy
    }
    return null;
  }

  // --- GMAIL ---
  if (host === 'mail.google.com') {
    const accountMatch = window.location.pathname.match(/\/mail\/u\/(\d+)/);
    const accountIdx = accountMatch ? accountMatch[1] : '0';

    // Find ik token from page HTML / scripts or globals
    let ik = '';
    try {
      if (Array.isArray(window.GLOBALS) && typeof window.GLOBALS[9] === 'string') {
        ik = window.GLOBALS[9];
      }
    } catch { /* ignore */ }

    if (!ik) {
      const html = document.documentElement.innerHTML;
      const m1 = html.match(/"ik"\s*:\s*"([a-f0-9]{6,20})"/i);
      const m2 = html.match(/[?&]ik=([a-f0-9]{6,20})/i);
      const m3 = html.match(/var\s+GLOBALS\s*=\s*\[(?:[^,\]]*,){9}\s*"([a-f0-9]{6,20})"/i);
      ik = (m1 && m1[1]) || (m2 && m2[1]) || (m3 && m3[1]) || '';
    }

    // Locate the currently open/expanded message in the Gmail thread
    const expandedNodes = Array.from(document.querySelectorAll('.h7 [data-legacy-message-id], [data-legacy-message-id]'))
      .filter((el) => el.offsetParent !== null);
    const targetNode = expandedNodes.length > 0 ? expandedNodes[expandedNodes.length - 1] : null;

    const legacyId = targetNode?.getAttribute('data-legacy-message-id') || '';
    const permMsgIdRaw =
      targetNode?.getAttribute('data-message-id') ||
      document.querySelector('[data-message-id]')?.getAttribute('data-message-id') ||
      '';
    const permMsgId = permMsgIdRaw.replace(/^#/, '');

    // Check if user is even viewing an open email
    const subjectEl = document.querySelector('h2.hP');
    if (!legacyId && !permMsgId && !subjectEl) {
      return {
        error: 'Otvori konkretan mail u Gmailu (ne listu inboxa), pa klikni ponovo.'
      };
    }

    // Try downloading raw .eml with attachments
    const base = `https://mail.google.com/mail/u/${accountIdx}/`;
    const candidateUrls = [];
    if (ik && permMsgId) {
      candidateUrls.push(`${base}?ik=${encodeURIComponent(ik)}&view=om&permmsgid=${encodeURIComponent(permMsgId)}&download=1`);
      candidateUrls.push(`${base}?ik=${encodeURIComponent(ik)}&view=om&permmsgid=${encodeURIComponent(permMsgId)}`);
    }
    if (ik && legacyId) {
      candidateUrls.push(`${base}?ui=2&ik=${encodeURIComponent(ik)}&view=om&th=${encodeURIComponent(legacyId)}&download=1`);
      candidateUrls.push(`${base}?ui=2&ik=${encodeURIComponent(ik)}&view=om&th=${encodeURIComponent(legacyId)}`);
    }
    if (legacyId) {
      candidateUrls.push(`${base}?view=om&th=${encodeURIComponent(legacyId)}&download=1`);
    }

    for (const url of candidateUrls) {
      const emlText = await tryFetchEml(url);
      if (emlText) {
        return {
          kind: 'eml',
          fileName: `${legacyId || 'gmail_poruka'}.eml`,
          emlText,
          sourceUrl: window.location.href,
          sourceApp: 'gmail'
        };
      }
    }

    // Guaranteed fallback: structured DOM capture -> /api/ingest/email-json
    const subject = (subjectEl?.textContent || document.title || '(Bez naslova)').trim();
    const senderEls = Array.from(document.querySelectorAll('span.gD')).filter((el) => el.offsetParent !== null);
    const senderEl = senderEls.length > 0 ? senderEls[senderEls.length - 1] : document.querySelector('span.gD');
    const senderName = senderEl?.getAttribute('name') || senderEl?.textContent?.trim() || null;
    const senderEmail = senderEl?.getAttribute('email') || null;

    const bodyEls = Array.from(document.querySelectorAll('.a3s.aiL')).filter((el) => el.offsetParent !== null);
    const bodyEl = bodyEls.length > 0 ? bodyEls[bodyEls.length - 1] : document.querySelector('.a3s');
    const body = (bodyEl?.innerText || '').trim();

    return {
      kind: 'json',
      payload: {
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

    // Extract sender name & email from Outlook Web persona / From header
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

    // Deterministic ID from Outlook Web URL /id/<itemId> so repeated clicks deduplicate
    const urlIdMatch = window.location.pathname.match(/\/id\/([^/?#]+)/i);
    const deterministicId = urlIdMatch ? `owa:${decodeURIComponent(urlIdMatch[1])}` : null;

    return {
      kind: 'json',
      payload: {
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
