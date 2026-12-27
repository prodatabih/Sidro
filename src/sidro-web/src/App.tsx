import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  AlertCircle,
  Anchor,
  Calendar,
  CalendarClock,
  Check,
  CheckCircle2,
  Clock,
  FileText,
  HelpCircle,
  Inbox,
  Layers,
  Lock,
  Mail,
  Paperclip,
  Plus,
  Search,
  Settings,
  Sparkles,
  Upload,
  X,
} from 'lucide-react';
import { api, ApiError, getBearerToken, setBearerToken } from './api';
import { FailedIngestsView } from './components/FailedIngestsView';
import { ItemDetail } from './components/ItemDetail';
import { SettingsView } from './components/SettingsView';
import { ShortcutsModal } from './components/ShortcutsModal';
import { WebVaultView } from './components/WebVaultView';
import {
  countPendingOfflineChanges,
  createOfflineCapture,
  searchOfflineItems,
  syncPwaWithServer,
} from './offline/sidroDb';
import { takePendingShares } from './offline/shareQueue';
import { parseQuickCapture } from './quickCaptureParser';
import type { Category, ItemDetail as ItemDetailType, ItemListEntry, Status, SyncStatus, SystemStatus } from './types';

type NavView =
  | { kind: 'inbox' }
  | { kind: 'proposals' }
  | { kind: 'today' }
  | { kind: 'overdue' }
  | { kind: 'week' }
  | { kind: 'all' }
  | { kind: 'done' }
  | { kind: 'category'; categoryId: string }
  | { kind: 'source'; sourceType: 'email' | 'pdf' | 'manual' }
  | { kind: 'failed' }
  | { kind: 'settings' };

interface ToastState {
  message: string;
  actionLabel?: string;
  onAction?: () => void;
}

function getLocalTodayIso(): string {
  const d = new Date();
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}

/**
 * Safely renders FTS5 <mark>...</mark> snippets without dangerouslySetInnerHTML.
 */
function renderSafeSnippet(snippet: string) {
  const parts = snippet.split(/(<mark>.*?<\/mark>)/g);
  return parts.map((part, idx) => {
    if (part.startsWith('<mark>') && part.endsWith('</mark>')) {
      return <mark key={idx}>{part.slice(6, -7)}</mark>;
    }
    return <span key={idx}>{part}</span>;
  });
}

export function App() {
  const isVaultOrigin = window.location.hostname.toLowerCase().startsWith('sef.');

  const [authState, setAuthState] = useState<'loading' | 'ok' | 'locked'>('loading');
  const [accountPasswordInput, setAccountPasswordInput] = useState('');
  const [accountTotpInput, setAccountTotpInput] = useState('');
  const [manualKeyInput, setManualKeyInput] = useState('');
  const [authError, setAuthError] = useState<string | null>(null);
  const [isOnline, setIsOnline] = useState<boolean>(navigator.onLine);
  const [offlinePendingCount, setOfflinePendingCount] = useState<number>(0);

  const [view, setView] = useState<NavView>({ kind: 'all' });
  const [statuses, setStatuses] = useState<Status[]>([]);
  const [categories, setCategories] = useState<Category[]>([]);
  const [sysStatus, setSysStatus] = useState<SystemStatus | null>(null);
  const [syncStatus, setSyncStatus] = useState<SyncStatus | null>(null);

  const [items, setItems] = useState<ItemListEntry[]>([]);
  const [totalCount, setTotalCount] = useState(0);
  const [loadingItems, setLoadingItems] = useState(false);

  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [selectedDetail, setSelectedDetail] = useState<ItemDetailType | null>(null);

  const [captureInput, setCaptureInput] = useState('');
  const [searchInput, setSearchInput] = useState('');
  const [debouncedQuery, setDebouncedQuery] = useState('');
  const [filterHasAttachment, setFilterHasAttachment] = useState(false);

  const [isDragging, setIsDragging] = useState(false);
  const [dragShiftHeld, setDragShiftHeld] = useState(false);
  const [toast, setToast] = useState<ToastState | null>(null);
  const [showShortcuts, setShowShortcuts] = useState(false);
  const [activeHotkey, setActiveHotkey] = useState('Ctrl+Alt+Space');

  const captureRef = useRef<HTMLInputElement>(null);
  const searchRef = useRef<HTMLInputElement>(null);
  const fileInputRef = useRef<HTMLInputElement>(null);
  const dragDepthRef = useRef(0);
  const toastTimerRef = useRef<number | null>(null);

  const showToast = useCallback((message: string, actionLabel?: string, onAction?: () => void) => {
    if (toastTimerRef.current) window.clearTimeout(toastTimerRef.current);
    setToast({ message, actionLabel, onAction });
    toastTimerRef.current = window.setTimeout(() => setToast(null), actionLabel ? 6000 : 2800);
  }, []);

  // Track browser online/offline state and flush Dexie queue when back online
  useEffect(() => {
    const onOnline = () => {
      setIsOnline(true);
      if (authState === 'ok' && !isVaultOrigin) {
        syncPwaWithServer(getBearerToken())
          .then(async (r) => {
            setOfflinePendingCount(await countPendingOfflineChanges());
            if (r.pushed > 0 || r.pulled > 0) {
              showToast(`Sinhronizovano (${r.pushed} poslano, ${r.pulled} preuzeto).`);
            }
          })
          .catch(() => {});
      }
    };
    const onOffline = () => setIsOnline(false);
    window.addEventListener('online', onOnline);
    window.addEventListener('offline', onOffline);
    return () => {
      window.removeEventListener('online', onOnline);
      window.removeEventListener('offline', onOffline);
    };
  }, [authState, isVaultOrigin, showToast]);

  // Bootstrap authentication: exchange ?code=... from Sidro.Tray or verify existing session cookie
  useEffect(() => {
    const bootstrap = async () => {
      const url = new URL(window.location.href);
      const code = url.searchParams.get('code');

      if (code) {
        try {
          await api.exchangeCode(code);
          url.searchParams.delete('code');
          window.history.replaceState({}, '', url.pathname + url.search + url.hash);
          setAuthState('ok');
          return;
        } catch {
          // Fall through and check existing session
        }
      }

      if (!navigator.onLine && !isVaultOrigin) {
        // Offline PWA launch: allow browsing cached Dexie data
        setAuthState('ok');
        return;
      }

      try {
        await api.me();
        setAuthState('ok');
      } catch {
        setAuthState('locked');
      }
    };

    void bootstrap();
  }, [isVaultOrigin]);

  const loadReferenceData = useCallback(async () => {
    if (!navigator.onLine) return;
    const [cats, sts, st, ss] = await Promise.all([
      api.listCategories(),
      api.listStatuses(),
      api.status(),
      api.getSyncStatus().catch(() => null),
    ]);
    setCategories(cats);
    setStatuses(sts);
    setSysStatus(st);
    setSyncStatus(ss);
    setOfflinePendingCount(await countPendingOfflineChanges().catch(() => 0));
  }, []);

  useEffect(() => {
    if (authState === 'ok' && !isVaultOrigin) {
      void loadReferenceData();
      if (navigator.onLine) {
        syncPwaWithServer(getBearerToken())
          .then(async () => setOfflinePendingCount(await countPendingOfflineChanges()))
          .catch(() => {});
      }
    }
  }, [authState, isVaultOrigin, loadReferenceData]);

  // 200ms debounce for FTS5 search per Sidro v3 specification
  useEffect(() => {
    const t = window.setTimeout(() => setDebouncedQuery(searchInput.trim()), 200);
    return () => window.clearTimeout(t);
  }, [searchInput]);

  const loadItems = useCallback(async () => {
    if (authState !== 'ok') return;
    if (view.kind === 'settings' || view.kind === 'failed') return;

    setLoadingItems(true);
    try {
      if (!navigator.onLine) {
        const cached = await searchOfflineItems(debouncedQuery);
        const mapped: ItemListEntry[] = cached.map((r) => ({
          id: r.id,
          parentId: r.parentId,
          title: r.title,
          bodyPreview: r.body ? r.body.slice(0, 160) : null,
          snippet: null,
          sourceType: r.sourceType,
          sourceApp: r.sourceApp,
          senderName: r.senderName,
          senderEmail: r.senderEmail,
          receivedAt: r.receivedAt,
          statusId: r.statusId,
          statusName: 'Offline',
          statusColor: '#64748b',
          isClosed: false,
          priority: r.priority,
          dueOn: r.dueOn,
          dueTime: r.dueTime,
          aiAccess: r.aiAccess,
          aiAccessWhy: r.aiAccessWhy,
          aiSummary: r.aiSummary,
          attachmentCount: 0,
          subtaskCount: 0,
          completedSubtaskCount: 0,
          hasPendingProposal: false,
          categories: [],
          createdAt: r.createdAt,
          updatedAt: r.updatedAt,
        }));
        setItems(mapped);
        setTotalCount(mapped.length);
        return;
      }

      const defaultStatus = statuses.find((s) => s.isDefault);
      const closedStatus = statuses.find((s) => s.isClosed);

      const params: Record<string, string | number | boolean | undefined> = {
        q: debouncedQuery || undefined,
        hasAttachment: filterHasAttachment ? true : undefined,
        limit: 100,
      };

      if (view.kind === 'inbox' && defaultStatus) {
        params.statusId = defaultStatus.id;
      } else if (view.kind === 'proposals') {
        params.hasPendingProposal = true;
      } else if (view.kind === 'today') {
        params.due = 'today';
      } else if (view.kind === 'overdue') {
        params.due = 'overdue';
      } else if (view.kind === 'week') {
        params.due = 'week';
      } else if (view.kind === 'done' && closedStatus) {
        params.statusId = closedStatus.id;
        params.includeClosed = true;
      } else if (view.kind === 'category') {
        params.categoryId = view.categoryId;
      } else if (view.kind === 'source') {
        params.sourceType = view.sourceType;
      }

      // When actively searching, include closed if user is in Done view; otherwise default open
      const page = await api.listItems(params);
      setItems(page.items);
      setTotalCount(page.totalCount);
    } catch (err) {
      if (err instanceof ApiError && err.status === 401) {
        setAuthState('locked');
      } else {
        showToast(err instanceof Error ? err.message : 'Greška pri učitavanju stavki.');
      }
    } finally {
      setLoadingItems(false);
    }
  }, [authState, view, statuses, debouncedQuery, filterHasAttachment, showToast]);

  useEffect(() => {
    void loadItems();
  }, [loadItems]);

  // Load detail when selectedId changes
  useEffect(() => {
    if (!selectedId || authState !== 'ok') {
      setSelectedDetail(null);
      return;
    }
    let cancelled = false;
    api
      .getItem(selectedId)
      .then((d) => {
        if (!cancelled) setSelectedDetail(d);
      })
      .catch(() => {
        if (!cancelled) setSelectedDetail(null);
      });
    return () => {
      cancelled = true;
    };
  }, [selectedId, authState]);

  // Poll status lightly when OCR jobs are pending
  useEffect(() => {
    if (authState !== 'ok' || !sysStatus || sysStatus.pendingOcr === 0) return;
    const t = window.setInterval(async () => {
      const st = await api.status();
      setSysStatus(st);
      if (st.pendingOcr === 0) {
        void loadItems();
        if (selectedId) {
          api.getItem(selectedId).then(setSelectedDetail).catch(() => {});
        }
      }
    }, 2500);
    return () => window.clearInterval(t);
  }, [authState, sysStatus, loadItems, selectedId]);

  const parsedCapture = useMemo(
    () => parseQuickCapture(captureInput, categories),
    [captureInput, categories]
  );

  const handleQuickCapture = async (e: React.FormEvent) => {
    e.preventDefault();
    const raw = captureInput.trim();
    if (!raw) return;

    if (!navigator.onLine) {
      if (parsedCapture.openVault) {
        showToast('Sef otvori preko svoje Sef adrese.');
        setCaptureInput('');
        return;
      }
      const defaultStatusId = statuses.find((s) => s.isDefault)?.id ?? '01950000-0000-7000-8000-000000000001';
      await createOfflineCapture({
        title: parsedCapture.title || raw,
        statusId: defaultStatusId,
        priority: parsedCapture.priority,
        dueOn: parsedCapture.dueOn,
        dueTime: parsedCapture.dueTime,
        isPrivate: parsedCapture.isPrivate,
        categoryIds: parsedCapture.categories.map((c) => c.id),
      });
      setOfflinePendingCount(await countPendingOfflineChanges());
      setCaptureInput('');
      showToast('Sačuvano offline (sinhronizuje se čim se vrati mreža).');
      await loadItems();
      return;
    }

    try {
      const res = await api.createItem({ rawLine: raw });
      if ('openVault' in res && res.openVault) {
        showToast('Sef se otvara u nativnom prozoru: koristi !sef u brzom unosu ili desni klik na Sidro → Otvori Sef.');
        setCaptureInput('');
        return;
      }
      setCaptureInput('');
      showToast('Sačuvano');
      if (view.kind === 'settings' || view.kind === 'failed') {
        setView({ kind: 'all' });
      }
      await Promise.all([loadItems(), loadReferenceData()]);
    } catch (err) {
      showToast(err instanceof Error ? err.message : 'Unos nije uspio.');
    }
  };

  const handleToggleDone = async (entry: ItemListEntry, e: React.MouseEvent) => {
    e.stopPropagation();
    const closedStatus = statuses.find((s) => s.isClosed);
    const defaultStatus = statuses.find((s) => s.isDefault) ?? statuses[0];
    const targetStatusId = entry.isClosed ? defaultStatus?.id : closedStatus?.id;
    if (!targetStatusId) return;

    try {
      const updated = await api.updateItem(entry.id, { statusId: targetStatusId });
      if (selectedDetail?.id === entry.id) setSelectedDetail(updated);
      await Promise.all([loadItems(), loadReferenceData()]);
      showToast(entry.isClosed ? 'Stavka vraćena u otvorene' : 'Završeno');
    } catch (err) {
      showToast(err instanceof Error ? err.message : 'Greška pri izmjeni statusa.');
    }
  };

  const handleFilesIngest = useCallback(
    async (files: FileList | File[], isPrivate: boolean) => {
      const list = Array.from(files);
      if (list.length === 0) return;

      for (const file of list) {
        try {
          const res = await api.ingestFile(file, isPrivate);
          if (res.duplicate) {
            showToast(`Već postoji: ${res.item.title}`);
          } else if (res.restored) {
            showToast(`Vraćeno iz obrisanih: ${res.item.title}`);
          } else {
            const attNote =
              res.attachmentsAdded > 0
                ? ` + ${res.attachmentsAdded} ${res.attachmentsAdded === 1 ? 'prilog' : 'priloga'}`
                : '';
            const label = res.item.sourceType === 'email' ? 'Mail učitan' : 'PDF učitan';
            showToast(`${label}${attNote}${isPrivate ? ' (privatno)' : ''}`);
          }
          setSelectedId(res.item.id);
        } catch (err) {
          showToast(err instanceof Error ? err.message : `Greška za ${file.name}`);
        }
      }

      if (view.kind === 'settings' || view.kind === 'failed') {
        setView({ kind: 'all' });
      }
      await Promise.all([loadItems(), loadReferenceData()]);
    },
    [loadItems, loadReferenceData, showToast, view.kind]
  );

  const shareProcessingRef = useRef(false);

  // Android Web Share Target ("Podijeli -> Sidro") consumer
  useEffect(() => {
    if (authState !== 'ok' || isVaultOrigin || shareProcessingRef.current) return;

    const url = new URL(window.location.href);
    const shareId = url.searchParams.get('share');
    const shareTitle = url.searchParams.get('share_title')?.trim() || '';
    const shareText = url.searchParams.get('share_text')?.trim() || '';
    const shareUrl = url.searchParams.get('share_url')?.trim() || '';
    const shareRetry = url.searchParams.get('share_retry');
    const shareError = url.searchParams.get('share_error');

    const hasUrlShareParams = Boolean(shareId || shareTitle || shareText || shareUrl || shareRetry || shareError);

    const run = async () => {
      shareProcessingRef.current = true;
      try {
        if (hasUrlShareParams) {
          for (const k of ['share', 'share_title', 'share_text', 'share_url', 'share_retry', 'share_error']) {
            url.searchParams.delete(k);
          }
          window.history.replaceState({}, '', url.pathname + url.search + url.hash);
        }

        if (shareError) {
          showToast('Dijeljenje u Sidro nije uspjelo. Pokušaj ponovo.');
          return;
        }
        if (shareRetry) {
          showToast('Sidro je sada spreman za „Podijeli → Sidro” — ponovi dijeljenje.');
          return;
        }

        const queued = await takePendingShares(shareId);
        if (shareTitle || shareText || shareUrl) {
          queued.push({
            id: 'url-share',
            title: shareTitle,
            text: shareText,
            url: shareUrl,
            files: [],
            createdAt: new Date().toISOString(),
          });
        }

        if (queued.length === 0) return;

        let lastItemId: string | null = null;
        let importedCount = 0;

        for (const payload of queued) {
          const textParts: string[] = [];
          if (payload.text) textParts.push(payload.text);
          if (payload.url && !payload.text.includes(payload.url)) {
            textParts.push(payload.url);
          }
          const combinedBody = textParts.join('\n\n').trim();

          if (payload.files.length > 0) {
            if (!navigator.onLine) {
              showToast('Za uvoz PDF/mail fajlova potrebna je internet veza.');
              continue;
            }
            for (const qf of payload.files) {
              try {
                const file = new File([qf.blob], qf.name || 'prilog.pdf', {
                  type: qf.type || 'application/octet-stream',
                });
                const res = await api.ingestFile(file, false, 'android-share');
                lastItemId = res.item.id;
                importedCount++;
                // If Android also passed shared note/text alongside a standalone PDF, preserve it on the item
                if (!res.duplicate && res.item.sourceType === 'pdf' && combinedBody && !res.item.body) {
                  await api.updateItem(res.item.id, { body: combinedBody }).catch(() => {});
                }
              } catch (err) {
                showToast(err instanceof Error ? err.message : `Greška za ${qf.name}`);
              }
            }
          } else if (payload.title || combinedBody) {
            const firstLine = payload.text
              .split(/\r?\n/)
              .map((l) => l.trim())
              .find((l) => l.length > 0);
            const rawTitle = payload.title || firstLine || payload.url || 'Podijeljeno sa mobitela';
            const cleanTitle = rawTitle.length > 160 ? rawTitle.slice(0, 157) + '…' : rawTitle;
            const bodyToSave = combinedBody === cleanTitle ? '' : combinedBody;

            if (!navigator.onLine) {
              const defaultStatusId = statuses.find((s) => s.isDefault)?.id ?? statuses[0]?.id ?? '';
              const saved = await createOfflineCapture({
                title: cleanTitle,
                body: bodyToSave,
                statusId: defaultStatusId,
                priority: 2,
                dueOn: null,
                dueTime: null,
                isPrivate: false,
                categoryIds: [],
              });
              lastItemId = saved.id;
              importedCount++;
              setOfflinePendingCount(await countPendingOfflineChanges());
            } else {
              const res = await api.createItem({ title: cleanTitle, body: bodyToSave });
              if ('id' in res) {
                lastItemId = res.id;
                importedCount++;
              }
            }
          }
        }

        if (importedCount > 0) {
          if (lastItemId) setSelectedId(lastItemId);
          setView({ kind: 'inbox' });
          await Promise.all([loadItems(), loadReferenceData()]);
          showToast(
            importedCount === 1
              ? 'Podijeljeno prebačeno u Sidro.'
              : `Prebačeno ${importedCount} stavki u Sidro.`
          );
        }
      } catch (err) {
        showToast(err instanceof Error ? err.message : 'Dijeljenje u Sidro nije uspjelo.');
      } finally {
        shareProcessingRef.current = false;
      }
    };

    void run();
  }, [authState, isVaultOrigin, loadItems, loadReferenceData, showToast, statuses]);

  // Global drag-and-drop for .eml, .msg, .pdf
  useEffect(() => {
    if (authState !== 'ok') return;

    const onDragEnter = (e: DragEvent) => {
      if (!e.dataTransfer?.types.includes('Files')) return;
      e.preventDefault();
      dragDepthRef.current++;
      setIsDragging(true);
      setDragShiftHeld(e.shiftKey);
    };
    const onDragOver = (e: DragEvent) => {
      if (!e.dataTransfer?.types.includes('Files')) return;
      e.preventDefault();
      setDragShiftHeld(e.shiftKey);
    };
    const onDragLeave = (e: DragEvent) => {
      e.preventDefault();
      dragDepthRef.current = Math.max(0, dragDepthRef.current - 1);
      if (dragDepthRef.current === 0) setIsDragging(false);
    };
    const onDrop = (e: DragEvent) => {
      e.preventDefault();
      dragDepthRef.current = 0;
      setIsDragging(false);
      if (e.dataTransfer?.files?.length) {
        void handleFilesIngest(e.dataTransfer.files, e.shiftKey);
      }
    };

    window.addEventListener('dragenter', onDragEnter);
    window.addEventListener('dragover', onDragOver);
    window.addEventListener('dragleave', onDragLeave);
    window.addEventListener('drop', onDrop);
    return () => {
      window.removeEventListener('dragenter', onDragEnter);
      window.removeEventListener('dragover', onDragOver);
      window.removeEventListener('dragleave', onDragLeave);
      window.removeEventListener('drop', onDrop);
    };
  }, [authState, handleFilesIngest]);

  // Keyboard shortcuts: n (new capture), / (search), j/k (navigate), Esc (close detail)
  useEffect(() => {
    if (authState !== 'ok') return;

    const onKeyDown = (e: KeyboardEvent) => {
      const target = e.target as HTMLElement | null;
      const inInput =
        target &&
        (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.tagName === 'SELECT');

      if (e.key === 'Escape') {
        if (showShortcuts) {
          setShowShortcuts(false);
        } else if (inInput) {
          target.blur();
        } else if (selectedId) {
          setSelectedId(null);
        }
        return;
      }

      if (inInput) return;

      if (e.key === '?') {
        e.preventDefault();
        setShowShortcuts((v) => !v);
      } else if (e.key === 'n') {
        e.preventDefault();
        captureRef.current?.focus();
      } else if (e.key === '/') {
        e.preventDefault();
        searchRef.current?.focus();
      } else if (e.key === 'j' && items.length > 0) {
        e.preventDefault();
        const idx = items.findIndex((i) => i.id === selectedId);
        const next = items[Math.min(items.length - 1, idx + 1)];
        if (next) setSelectedId(next.id);
      } else if (e.key === 'k' && items.length > 0) {
        e.preventDefault();
        const idx = items.findIndex((i) => i.id === selectedId);
        const prev = items[Math.max(0, idx - 1)];
        if (prev) setSelectedId(prev.id);
      }
    };

    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [authState, items, selectedId, showShortcuts]);

  const handleAccountLogin = async (e: React.FormEvent) => {
    e.preventDefault();
    setAuthError(null);
    try {
      await api.login(accountPasswordInput, accountTotpInput.trim() || undefined);
      setAccountPasswordInput('');
      setAccountTotpInput('');
      setAuthState('ok');
    } catch (err) {
      setAuthError(err instanceof Error ? err.message : 'Prijava nije uspjela.');
    }
  };

  const handleManualUnlock = async (e: React.FormEvent) => {
    e.preventDefault();
    setAuthError(null);
    setBearerToken(manualKeyInput);
    try {
      await api.me();
      setAuthState('ok');
    } catch {
      setBearerToken(null);
      setAuthError('Ključ nije ispravan. Otvori Sidro iz tray ikone ili provjeri local.key.');
    }
  };

  if (authState === 'loading') {
    return (
      <div className="auth-screen">
        <div style={{ color: 'var(--text-muted)', display: 'flex', alignItems: 'center', gap: 10 }}>
          <Anchor size={20} color="var(--accent)" /> Učitavanje Sidra…
        </div>
      </div>
    );
  }

  if (authState === 'locked') {
    const isRemoteHost =
      window.location.hostname !== '127.0.0.1' && window.location.hostname !== 'localhost';
    return (
      <div className="auth-screen">
        <div className="auth-card">
          <div className="brand" style={{ padding: 0, marginBottom: 18 }}>
            <div className="brand-mark">
              <Anchor size={16} />
            </div>
            <div>
              <span className="brand-title">{isVaultOrigin ? 'Sidro Sef' : 'Sidro v3'}</span>
              <span className="brand-sub">
                {isRemoteHost ? 'Prijava na server' : 'Lokalni pristup je zaštićen'}
              </span>
            </div>
          </div>

          {isRemoteHost ? (
            <form onSubmit={handleAccountLogin}>
              <div className="field-group" style={{ marginBottom: 12 }}>
                <label className="field-label" htmlFor="acct-pwd-input">
                  {isVaultOrigin ? 'Lozinka Sidro naloga (ista kao za sidro.biztools.ba)' : 'Lozinka naloga'}
                </label>
                <input
                  id="acct-pwd-input"
                  type="password"
                  className="input-control"
                  value={accountPasswordInput}
                  onChange={(e) => setAccountPasswordInput(e.target.value)}
                  autoCapitalize="none"
                  autoCorrect="off"
                  autoComplete="current-password"
                  spellCheck={false}
                  autoFocus
                />
              </div>
              <div className="field-group" style={{ marginBottom: 14 }}>
                <label className="field-label" htmlFor="acct-totp-input">TOTP kod (ako je uključen)</label>
                <input
                  id="acct-totp-input"
                  type="text"
                  inputMode="numeric"
                  className="input-control"
                  placeholder="6 cifara (opcionalno)"
                  value={accountTotpInput}
                  onChange={(e) => setAccountTotpInput(e.target.value)}
                />
              </div>
              {authError && (
                <div style={{ color: 'var(--danger)', fontSize: 12.5, marginBottom: 12 }}>{authError}</div>
              )}
              <button type="submit" className="btn btn-primary" style={{ width: '100%' }}>
                Prijavi se
              </button>
            </form>
          ) : (
            <form onSubmit={handleManualUnlock}>
              <p style={{ margin: '0 0 16px', color: 'var(--text-secondary)', fontSize: 13.5 }}>
                Za najbrži ulaz bez ključa, klikni <strong>Otvori Sidro</strong> na Sidro ikoni u Windows tray-u.
                Alternativno, zalijepi lokalni API ključ:
              </p>
              <div className="field-group" style={{ marginBottom: 14 }}>
                <label className="field-label" htmlFor="local-key-input">Lokalni API ključ</label>
                <input
                  id="local-key-input"
                  type="password"
                  className="input-control"
                  placeholder="sidro_local_..."
                  value={manualKeyInput}
                  onChange={(e) => setManualKeyInput(e.target.value)}
                />
              </div>
              {authError && (
                <div style={{ color: 'var(--danger)', fontSize: 12.5, marginBottom: 12 }}>{authError}</div>
              )}
              <button type="submit" className="btn btn-primary" style={{ width: '100%' }}>
                Otvori Sidro
              </button>
            </form>
          )}
        </div>
      </div>
    );
  }

  // Strict origin isolation for Sef on web/mobile (spec line 442): NEVER render emails/attachments on sef.* origin
  if (isVaultOrigin) {
    return <WebVaultView />;
  }

  const todayIso = getLocalTodayIso();
  const failedTotal = (sysStatus?.failedIngests ?? 0) + (sysStatus?.failedOcr ?? 0);

  const viewTitle = (() => {
    if (debouncedQuery) return `Pretraga: “${debouncedQuery}”`;
    switch (view.kind) {
      case 'inbox': return 'Inbox';
      case 'proposals': return 'Čeka AI potvrdu';
      case 'today': return 'Danas';
      case 'overdue': return 'Zakašnjelo';
      case 'week': return 'Ova sedmica';
      case 'all': return 'Sve otvoreno';
      case 'done': return 'Završeno';
      case 'category': return categories.find((c) => c.id === view.categoryId)?.name ?? 'Kategorija';
      case 'source':
        return view.sourceType === 'email' ? 'Mailovi' : view.sourceType === 'pdf' ? 'PDF dokumenti' : 'Ručni unos';
      default: return 'Sidro';
    }
  })();

  const hasCapturePreview =
    captureInput.trim().length > 0 &&
    (parsedCapture.categories.length > 0 ||
      parsedCapture.dueOn !== null ||
      parsedCapture.priority !== 2 ||
      parsedCapture.isPrivate ||
      parsedCapture.openVault);

  return (
    <div className="app-shell">
      {/* Sidebar */}
      <nav className="sidebar" aria-label="Navigacija">
        <div className="brand">
          <div className="brand-mark">
            <Anchor size={16} />
          </div>
          <div>
            <span className="brand-title">Sidro</span>
            <span className="brand-sub">v3 · Standalone</span>
          </div>
        </div>

        <div className="nav-section">
          <div className="nav-heading">Pogledi</div>
          <button
            type="button"
            className={`nav-item ${view.kind === 'all' ? 'active' : ''}`}
            onClick={() => setView({ kind: 'all' })}
          >
            <Layers size={15} /> Sve otvoreno
            {sysStatus && <span className="nav-count">{sysStatus.openItems}</span>}
          </button>
          <button
            type="button"
            className={`nav-item ${view.kind === 'inbox' ? 'active' : ''}`}
            onClick={() => setView({ kind: 'inbox' })}
          >
            <Inbox size={15} /> Inbox
          </button>
          <button
            type="button"
            className={`nav-item ${view.kind === 'proposals' ? 'active' : ''}`}
            onClick={() => setView({ kind: 'proposals' })}
          >
            <Sparkles size={15} /> Čeka AI potvrdu
            {sysStatus && sysStatus.pendingProposals > 0 && (
              <span className="nav-badge-alert" style={{ background: 'var(--accent)' }}>
                {sysStatus.pendingProposals}
              </span>
            )}
          </button>
          <button
            type="button"
            className={`nav-item ${view.kind === 'today' ? 'active' : ''}`}
            onClick={() => setView({ kind: 'today' })}
          >
            <Calendar size={15} /> Danas
          </button>
          <button
            type="button"
            className={`nav-item ${view.kind === 'overdue' ? 'active' : ''}`}
            onClick={() => setView({ kind: 'overdue' })}
          >
            <CalendarClock size={15} /> Zakašnjelo
          </button>
          <button
            type="button"
            className={`nav-item ${view.kind === 'week' ? 'active' : ''}`}
            onClick={() => setView({ kind: 'week' })}
          >
            <Clock size={15} /> Ova sedmica
          </button>
          <button
            type="button"
            className={`nav-item ${view.kind === 'done' ? 'active' : ''}`}
            onClick={() => setView({ kind: 'done' })}
          >
            <CheckCircle2 size={15} /> Završeno
          </button>
        </div>

        <div className="nav-section">
          <div className="nav-heading">Kategorije</div>
          {categories.map((cat) => (
            <button
              key={cat.id}
              type="button"
              className={`nav-item ${view.kind === 'category' && view.categoryId === cat.id ? 'active' : ''}`}
              onClick={() => setView({ kind: 'category', categoryId: cat.id })}
            >
              <span className="nav-dot" style={{ background: cat.color }} />
              <span style={{ overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                {cat.name}
              </span>
              {!cat.allowAi && <Lock size={11} style={{ marginLeft: 'auto', opacity: 0.55 }} />}
            </button>
          ))}
        </div>

        <div className="nav-section">
          <div className="nav-heading">Izvori</div>
          <button
            type="button"
            className={`nav-item ${view.kind === 'source' && view.sourceType === 'email' ? 'active' : ''}`}
            onClick={() => setView({ kind: 'source', sourceType: 'email' })}
          >
            <Mail size={15} /> Mailovi
          </button>
          <button
            type="button"
            className={`nav-item ${view.kind === 'source' && view.sourceType === 'pdf' ? 'active' : ''}`}
            onClick={() => setView({ kind: 'source', sourceType: 'pdf' })}
          >
            <FileText size={15} /> PDF dokumenti
          </button>
        </div>

        <div className="sidebar-footer">
          <button
            type="button"
            className={`nav-item ${view.kind === 'failed' ? 'active' : ''}`}
            onClick={() => {
              setSelectedId(null);
              setView({ kind: 'failed' });
            }}
          >
            <AlertCircle size={15} /> Neuspjeli unosi
            {failedTotal > 0 && <span className="nav-badge-alert">{failedTotal}</span>}
          </button>
          <button
            type="button"
            className={`nav-item ${view.kind === 'settings' ? 'active' : ''}`}
            onClick={() => {
              setSelectedId(null);
              setView({ kind: 'settings' });
            }}
          >
            <Settings size={15} /> Postavke
          </button>
          <button
            type="button"
            className="nav-item"
            onClick={() => {
              api.getSettings().then((s) => {
                if (s.hotkey) setActiveHotkey(s.hotkey);
              }).catch(() => {});
              setShowShortcuts(true);
            }}
          >
            <HelpCircle size={15} /> Kratice
            <span className="nav-count">?</span>
          </button>

          <div className="status-pill-bar" title="Stanje baze i sinhronizacije">
            <span
              className={
                !isOnline
                  ? 'status-dot-busy'
                  : sysStatus?.pendingOcr || (syncStatus?.pendingChanges ?? 0) > 0 || offlinePendingCount > 0
                    ? 'status-dot-busy'
                    : 'status-dot-ok'
              }
            />
            <span>
              {!isOnline
                ? `Offline${offlinePendingCount > 0 ? ` (${offlinePendingCount} čeka)` : ''}`
                : sysStatus?.pendingOcr
                  ? `OCR obrada (${sysStatus.pendingOcr})…`
                  : syncStatus?.enabled
                    ? `Sync · ${syncStatus.pendingChanges} čeka`
                    : 'Lokalno · spremno'}
            </span>
          </div>
        </div>
      </nav>

      {/* Main Content */}
      <main className="main-area">
        {/* Top Capture & Search Bar */}
        <header className="topbar">
          <div className="topbar-row">
            <form className="capture-box" onSubmit={handleQuickCapture}>
              <Plus size={16} color="var(--accent)" />
              <input
                ref={captureRef}
                id="quick-capture-input"
                type="text"
                className="capture-input"
                placeholder="Brzi unos… npr. Plati račun #računi @petak 14:00 !1 !p"
                value={captureInput}
                onChange={(e) => setCaptureInput(e.target.value)}
              />
              <span className="kbd-hint">n</span>
            </form>

            <div className="search-box">
              <Search size={15} color="var(--text-muted)" />
              <input
                ref={searchRef}
                id="search-input"
                type="text"
                className="search-input"
                placeholder="Pretraga (stavke, mailovi, PDF)…"
                value={searchInput}
                onChange={(e) => setSearchInput(e.target.value)}
              />
              {searchInput ? (
                <button
                  type="button"
                  className="btn-ghost"
                  style={{ padding: 2, border: 'none' }}
                  onClick={() => setSearchInput('')}
                  aria-label="Očisti pretragu"
                >
                  <X size={14} />
                </button>
              ) : (
                <span className="kbd-hint">/</span>
              )}
            </div>

            <input
              ref={fileInputRef}
              type="file"
              accept=".eml,.msg,.pdf"
              multiple
              style={{ display: 'none' }}
              onChange={(e) => {
                if (e.target.files?.length) {
                  void handleFilesIngest(e.target.files, false);
                  e.target.value = '';
                }
              }}
            />
            <button
              type="button"
              className="btn"
              title="Uvezi .eml, .msg ili .pdf (ili samo prevuci fajl bilo gdje na prozor)"
              onClick={() => fileInputRef.current?.click()}
            >
              <Upload size={14} /> Uvezi fajl
            </button>
          </div>

          {hasCapturePreview && (
            <div className="capture-preview">
              {parsedCapture.openVault ? (
                <span className="cat-chip">Otvara Sef (tajna se ne čuva u ovoj liniji)</span>
              ) : (
                <>
                  {parsedCapture.dueOn && (
                    <span className="due-tag today">
                      Rok: {parsedCapture.dueOn}
                      {parsedCapture.dueTime ? ` ${parsedCapture.dueTime}` : ''}
                    </span>
                  )}
                  {parsedCapture.priority !== 2 && (
                    <span className="cat-chip">
                      Prioritet: {parsedCapture.priority === 1 ? 'Visok (!1)' : 'Nizak (!3)'}
                    </span>
                  )}
                  {parsedCapture.categories.map((c) => (
                    <span key={c.id} className="cat-chip">
                      <span className="nav-dot" style={{ background: c.color }} />
                      #{c.name}
                    </span>
                  ))}
                  {parsedCapture.isPrivate && (
                    <span className="private-chip">
                      <Lock size={11} /> Privatno (bez AI)
                    </span>
                  )}
                </>
              )}
            </div>
          )}
        </header>

        {/* Workspace View Switcher */}
        {view.kind === 'settings' ? (
          <SettingsView
            categories={categories}
            statuses={statuses}
            onReferenceChanged={loadReferenceData}
            onNotify={(m) => showToast(m)}
          />
        ) : view.kind === 'failed' ? (
          <FailedIngestsView
            onChanged={() => void loadReferenceData()}
            onSelectItem={(id) => {
              setView({ kind: 'all' });
              setSelectedId(id);
            }}
            onNotify={(m) => showToast(m)}
          />
        ) : (
          <div className={`workspace-split ${selectedDetail ? 'has-detail' : ''}`}>
            <section className="list-pane" aria-label="Lista stavki">
              <div className="list-header">
                <div className="list-title-group">
                  <h1 className="list-title">{viewTitle}</h1>
                  <span className="list-count">{totalCount}</span>
                </div>
                <div className="filter-pills">
                  <button
                    type="button"
                    className={`pill-btn ${filterHasAttachment ? 'active' : ''}`}
                    onClick={() => setFilterHasAttachment((v) => !v)}
                  >
                    <Paperclip size={12} /> Sa prilogom
                  </button>
                </div>
              </div>

              <div className="items-scroll">
                {loadingItems && items.length === 0 ? (
                  <div className="empty-state">Učitavanje…</div>
                ) : items.length === 0 ? (
                  <div className="empty-state">
                    <Anchor size={28} color="var(--border-strong)" />
                    <h3>{debouncedQuery ? 'Nema rezultata pretrage' : 'Lista je prazna'}</h3>
                    <p>
                      {debouncedQuery
                        ? 'Pokušaj sa kraćim korijenom riječi (npr. "racun" nalazi i "računa").'
                        : 'Ukucaj obavezu iznad ili prevuci mail (.eml, .msg) ili PDF direktno u ovaj prozor.'}
                    </p>
                  </div>
                ) : (
                  items.map((entry) => {
                    const isOverdue = !entry.isClosed && entry.dueOn !== null && entry.dueOn < todayIso;
                    const isToday = entry.dueOn === todayIso;
                    return (
                      <div
                        key={entry.id}
                        className={`item-row ${entry.id === selectedId ? 'selected' : ''} ${
                          entry.isClosed ? 'closed' : ''
                        }`}
                        onClick={() => setSelectedId(entry.id)}
                      >
                        <button
                          type="button"
                          className={`check-btn ${entry.isClosed ? 'checked' : ''}`}
                          onClick={(e) => void handleToggleDone(entry, e)}
                          aria-label={entry.isClosed ? 'Vrati u otvorene' : 'Završi stavku'}
                        >
                          <Check size={12} strokeWidth={3} />
                        </button>

                        <div className="item-content">
                          <div className="item-top">
                            <span className={`priority-dot priority-${entry.priority}`} />
                            <span className="item-title">{entry.title}</span>
                          </div>

                          <div className="item-meta">
                            {entry.sourceType === 'email' && (
                              <span className="source-tag">
                                <Mail size={12} />
                                {entry.senderName || entry.senderEmail || 'Mail'}
                              </span>
                            )}
                            {entry.sourceType === 'pdf' && (
                              <span className="source-tag">
                                <FileText size={12} /> PDF
                              </span>
                            )}
                            {entry.dueOn && (
                              <span
                                className={`due-tag ${
                                  isOverdue ? 'overdue' : isToday ? 'today' : ''
                                }`}
                              >
                                {entry.dueOn}
                                {entry.dueTime ? ` ${entry.dueTime}` : ''}
                              </span>
                            )}
                            {entry.attachmentCount > 0 && (
                              <span className="source-tag">
                                <Paperclip size={12} /> {entry.attachmentCount}
                              </span>
                            )}
                            {entry.subtaskCount > 0 && (
                              <span className="source-tag">
                                {entry.completedSubtaskCount}/{entry.subtaskCount}
                              </span>
                            )}
                            {entry.categories.map((c) => (
                              <span key={c.id} className="cat-chip">
                                <span className="nav-dot" style={{ background: c.color }} />
                                {c.name}
                              </span>
                            ))}
                            {entry.hasPendingProposal && (
                              <span className="proposal-badge">
                                <Sparkles size={10} /> Čeka potvrdu
                              </span>
                            )}
                            {entry.aiAccess === 'deny' && (
                              <span className="private-chip">
                                <Lock size={10} /> Privatno
                              </span>
                            )}
                          </div>

                          {entry.snippet ? (
                            <div className="item-snippet">{renderSafeSnippet(entry.snippet)}</div>
                          ) : entry.bodyPreview ? (
                            <div className="item-snippet" style={{ color: 'var(--text-muted)' }}>
                              {entry.bodyPreview}
                            </div>
                          ) : null}
                        </div>
                      </div>
                    );
                  })
                )}
              </div>
            </section>

            {selectedDetail && (
              <ItemDetail
                item={selectedDetail}
                statuses={statuses}
                categories={categories}
                onUpdated={(updated) => {
                  setSelectedDetail(updated);
                  void Promise.all([loadItems(), loadReferenceData()]);
                }}
                onDeleted={(deletedId) => {
                  setSelectedId(null);
                  setSelectedDetail(null);
                  void Promise.all([loadItems(), loadReferenceData()]);
                  showToast('Stavka obrisana', 'Vrati', () => {
                    void api.restoreItem(deletedId).then((restored) => {
                      setSelectedId(restored.id);
                      void Promise.all([loadItems(), loadReferenceData()]);
                      showToast('Stavka vraćena');
                    });
                  });
                }}
                onClose={() => setSelectedId(null)}
                onNotify={(m) => showToast(m)}
              />
            )}
          </div>
        )}
      </main>

      {/* Drag-and-drop overlay */}
      {isDragging && (
        <div className="drop-overlay">
          <div className="drop-card">
            <Upload size={34} color="var(--accent)" />
            <h2>Spusti fajl u Sidro</h2>
            <p>
              Podržani su <code>.eml</code>, <code>.msg</code> i <code>.pdf</code>
              {dragShiftHeld ? ' · PRIVATNO (Shift pritisnut)' : ' · drži Shift za privatni unos'}
            </p>
          </div>
        </div>
      )}

      {/* Shortcuts cheat-sheet modal */}
      {showShortcuts && (
        <ShortcutsModal hotkey={activeHotkey} onClose={() => setShowShortcuts(false)} />
      )}

      {/* Unobtrusive toast notification */}
      {toast && (
        <div className="toast" role="status">
          <span>{toast.message}</span>
          {toast.actionLabel && toast.onAction && (
            <button
              type="button"
              className="toast-action"
              onClick={() => {
                toast.onAction?.();
                setToast(null);
              }}
            >
              {toast.actionLabel}
            </button>
          )}
        </div>
      )}
    </div>
  );
}
