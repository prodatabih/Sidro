import { useEffect, useMemo, useRef, useState } from 'react';
import { Copy, Eye, EyeOff, KeyRound, Lock, Plus, RefreshCw, ShieldAlert, Trash2 } from 'lucide-react';
import { api } from '../api';
import { foldOfflineText } from '../offline/sidroDb';
import {
  decryptVaultItemWeb,
  encryptVaultItemWeb,
  generateWebPassword,
  unwrapVaultKeyWithPasswordWeb,
  WrongVaultPasswordError,
  type WebVaultKdfParams,
  type WebVaultPayload,
} from '../offline/webVaultCrypto';
import type { VaultMetaDto } from '../types';

interface DecryptedEntry {
  id: string;
  keyVersion: number;
  payload: WebVaultPayload;
}

/**
 * Isolated Web/Mobile Sef screen (Phase 8).
 * Intended to be served on the dedicated `sef.<domena>` origin with strict CSP,
 * where email/attachment content is NEVER rendered.
 * Auto-locks 60 seconds after the tab/PWA goes to background (spec line 431).
 */
export function WebVaultView() {
  const [meta, setMeta] = useState<VaultMetaDto | null>(null);
  const [loadingMeta, setLoadingMeta] = useState(true);
  const [masterPwd, setMasterPwd] = useState('');
  const [unlockError, setUnlockError] = useState<string | null>(null);
  const [unlocking, setUnlocking] = useState(false);

  const vkRef = useRef<Uint8Array | null>(null);
  const bgLockTimerRef = useRef<number | null>(null);
  const clipTimerRef = useRef<number | null>(null);

  const [unlocked, setUnlocked] = useState(false);
  const [entries, setEntries] = useState<DecryptedEntry[]>([]);
  const [query, setQuery] = useState('');
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [revealSecret, setRevealSecret] = useState(false);
  const [statusMsg, setStatusMsg] = useState<string | null>(null);

  // Editor state
  const [editId, setEditId] = useState<string | null>(null);
  const [title, setTitle] = useState('');
  const [kind, setKind] = useState<WebVaultPayload['kind']>('password');
  const [username, setUsername] = useState('');
  const [secret, setSecret] = useState('');
  const [pin, setPin] = useState('');
  const [url, setUrl] = useState('');
  const [notes, setNotes] = useState('');

  const lockNow = (reason?: string) => {
    if (vkRef.current) {
      vkRef.current.fill(0);
      vkRef.current = null;
    }
    setUnlocked(false);
    setEntries([]);
    setSelectedId(null);
    setMasterPwd('');
    setSecret('');
    setPin('');
    if (reason) setStatusMsg(reason);
  };

  useEffect(() => {
    api
      .getVaultMeta()
      .then((m) => setMeta(m))
      .catch(() => setMeta(null))
      .finally(() => setLoadingMeta(false));
  }, []);

  const unlockedRef = useRef(false);
  useEffect(() => {
    unlockedRef.current = unlocked;
  }, [unlocked]);

  // Auto-lock 60 seconds after mobile PWA / tab goes to background (spec line 431).
  // Runs once on mount/unmount only — MUST NOT depend on [unlocked], otherwise unlocking triggers cleanup!
  useEffect(() => {
    const onVisibility = () => {
      if (document.hidden && unlockedRef.current) {
        if (bgLockTimerRef.current) window.clearTimeout(bgLockTimerRef.current);
        bgLockTimerRef.current = window.setTimeout(() => {
          lockNow('Sef je automatski zaključan nakon 60 sekundi u pozadini.');
        }, 60_000);
      } else if (!document.hidden && bgLockTimerRef.current) {
        window.clearTimeout(bgLockTimerRef.current);
        bgLockTimerRef.current = null;
      }
    };
    document.addEventListener('visibilitychange', onVisibility);
    return () => {
      document.removeEventListener('visibilitychange', onVisibility);
      if (bgLockTimerRef.current) window.clearTimeout(bgLockTimerRef.current);
      if (clipTimerRef.current) window.clearTimeout(clipTimerRef.current);
      if (vkRef.current) {
        vkRef.current.fill(0);
        vkRef.current = null;
      }
    };
  }, []);

  const handleUnlock = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!meta || !masterPwd) return;
    setUnlocking(true);
    setUnlockError(null);
    try {
      const kdfParams = JSON.parse(meta.kdfParamsJson) as WebVaultKdfParams;
      const vk = await unwrapVaultKeyWithPasswordWeb(masterPwd, meta.salt, meta.wrappedVkPassword, kdfParams);

      const cipherItems = await api.listVaultItems();
      const dec: DecryptedEntry[] = [];
      for (const rec of cipherItems) {
        if (rec.isDeleted) continue;
        const payload = await decryptVaultItemWeb(vk, rec.id, rec.keyVersion, rec.payloadEncrypted, rec.nonce);
        dec.push({ id: rec.id, keyVersion: rec.keyVersion, payload });
      }
      dec.sort((a, b) => a.payload.title.localeCompare(b.payload.title, 'bs'));

      vkRef.current = vk;
      setEntries(dec);
      setUnlocked(true);
      setMasterPwd('');
      setRevealSecret(false);
      setStatusMsg('Sef otključan u WebCrypto memoriji.');
    } catch (err) {
      if (err instanceof WrongVaultPasswordError) {
        setUnlockError('Pogrešna lozinka Sefa. Provjeri velika/mala slova i razmake klikom na ikonu oka.');
      } else {
        const detail = err instanceof Error ? `${err.name}: ${err.message}` : String(err);
        setUnlockError(`Greška pri otključavanju: ${detail}`);
      }
    } finally {
      setUnlocking(false);
    }
  };

  const startNew = () => {
    setEditId(null);
    setSelectedId(null);
    setTitle('');
    setKind('password');
    setUsername('');
    setSecret('');
    setPin('');
    setUrl('');
    setNotes('');
    setRevealSecret(false);
  };

  const selectEntry = (entry: DecryptedEntry) => {
    setSelectedId(entry.id);
    setEditId(entry.id);
    setTitle(entry.payload.title);
    setKind(entry.payload.kind);
    setUsername(entry.payload.username);
    setSecret(entry.payload.secret);
    setPin(entry.payload.pin);
    setUrl(entry.payload.url);
    setNotes(entry.payload.notes);
    setRevealSecret(false);
  };

  const handleSave = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!vkRef.current || !meta || !title.trim()) return;

    const id = editId ?? crypto.randomUUID();
    const payload: WebVaultPayload = {
      title: title.trim(),
      kind,
      username: username.trim(),
      secret,
      pin: pin.trim(),
      url: url.trim(),
      notes,
    };

    const { payloadEncrypted, nonce } = await encryptVaultItemWeb(vkRef.current, id, meta.keyVersion, payload);
    const now = new Date().toISOString();
    await api.saveVaultItem(id, {
      id,
      payloadEncrypted,
      nonce,
      keyVersion: meta.keyVersion,
      createdAt: now,
      updatedAt: now,
      updatedBy: 'pwa',
      isDeleted: false,
    });

    setEntries((prev) => {
      const next = prev.filter((x) => x.id !== id);
      next.push({ id, keyVersion: meta.keyVersion, payload });
      next.sort((a, b) => a.payload.title.localeCompare(b.payload.title, 'bs'));
      return next;
    });
    setEditId(id);
    setSelectedId(id);
    setStatusMsg('Zapis enkriptovan u browseru i sačuvan.');
  };

  const handleDelete = async () => {
    if (!editId) return;
    await api.deleteVaultItem(editId);
    setEntries((prev) => prev.filter((x) => x.id !== editId));
    startNew();
    setStatusMsg('Zapis obrisan iz Sefa.');
  };

  const copyBestEffort = async (val: string, label: string) => {
    if (!val) return;
    await navigator.clipboard.writeText(val);
    setStatusMsg(
      `${label} kopirano. Napomena: browser ne može isključiti istoriju međuspremnika; pokušat ćemo brisanje za 30 s.`
    );
    if (clipTimerRef.current) window.clearTimeout(clipTimerRef.current);
    clipTimerRef.current = window.setTimeout(() => {
      navigator.clipboard.writeText('').catch(() => {});
    }, 30_000);
  };

  const filtered = useMemo(() => {
    const q = foldOfflineText(query);
    if (!q) return entries;
    return entries.filter((e) =>
      foldOfflineText(`${e.payload.title} ${e.payload.username} ${e.payload.url} ${e.payload.notes}`).includes(q)
    );
  }, [entries, query]);

  if (loadingMeta) {
    return <div className="auth-screen">Učitavanje Sefa…</div>;
  }

  if (!meta) {
    return (
      <div className="auth-screen">
        <div className="auth-card">
          <h2 style={{ marginTop: 0 }}>Sef još nije kreiran</h2>
          <p style={{ color: 'var(--text-secondary)', fontSize: 13.5 }}>
            Prvo kreiraj Sef na svom laptopu (desni klik na <strong>Sidro · Spusti → Otvori Sef</strong>) i sinhronizuj ga sa serverom.
          </p>
        </div>
      </div>
    );
  }

  if (!unlocked) {
    return (
      <div className="auth-screen">
        <form className="auth-card" onSubmit={handleUnlock}>
          <div style={{ display: 'flex', alignItems: 'center', gap: 10, marginBottom: 14 }}>
            <KeyRound size={22} color="var(--accent)" />
            <div>
              <h2 style={{ margin: 0, fontSize: 18 }}>Sidro Sef (Web / Mobitel)</h2>
              <div style={{ fontSize: 12, color: 'var(--text-muted)' }}>
                Izolovani ekran · AES-256-GCM + Argon2id · v3.4
              </div>
            </div>
          </div>

          <div className="field-group" style={{ marginBottom: 12 }}>
            <label className="field-label" htmlFor="web-vault-pwd">
              Lozinka za otvaranje Sefa (ista kao na laptopu)
            </label>
            <div style={{ display: 'flex', gap: 6 }}>
              <input
                id="web-vault-pwd"
                type={revealSecret ? 'text' : 'password'}
                className="input-control"
                value={masterPwd}
                onChange={(e) => setMasterPwd(e.target.value)}
                autoCapitalize="none"
                autoCorrect="off"
                autoComplete="current-password"
                spellCheck={false}
                autoFocus
              />
              <button
                type="button"
                className="btn btn-sm"
                onClick={() => setRevealSecret((v) => !v)}
                aria-label="Prikaži ili sakrij lozinku"
                title={revealSecret ? 'Sakrij' : 'Prikaži'}
              >
                {revealSecret ? <EyeOff size={15} /> : <Eye size={15} />}
              </button>
            </div>
            {masterPwd.length > 0 && masterPwd !== masterPwd.trim() && (
              <div style={{ color: '#b45309', fontSize: 12, marginTop: 6 }}>
                Pažnja: tastatura je dodala razmak na početku ili kraju lozinke.
              </div>
            )}
          </div>

          {unlockError && <div style={{ color: 'var(--danger)', fontSize: 12.5, marginBottom: 10 }}>{unlockError}</div>}
          {statusMsg && <div style={{ color: 'var(--text-muted)', fontSize: 12, marginBottom: 10 }}>{statusMsg}</div>}

          <button type="submit" className="btn btn-primary" style={{ width: '100%' }} disabled={unlocking}>
            {unlocking ? 'Otključavanje (Argon2id)…' : 'Otključaj Sef'}
          </button>

          <button
            type="button"
            className="btn btn-sm"
            style={{ width: '100%', marginTop: 8 }}
            onClick={async () => {
              if ('serviceWorker' in navigator) {
                const regs = await navigator.serviceWorker.getRegistrations().catch(() => []);
                await Promise.all(regs.map((r) => r.unregister())).catch(() => {});
              }
              if ('caches' in window) {
                const keys = await caches.keys().catch(() => []);
                await Promise.all(keys.map((k) => caches.delete(k))).catch(() => {});
              }
              window.location.reload();
            }}
          >
            <RefreshCw size={13} /> Osvježi verziju (očisti keš)
          </button>
        </form>
      </div>
    );
  }

  return (
    <div style={{ minHeight: '100vh', background: 'var(--bg-canvas)', display: 'flex', flexDirection: 'column' }}>
      <header
        style={{
          background: '#fff',
          borderBottom: '1px solid var(--border)',
          padding: '12px 18px',
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'space-between',
          gap: 10,
          flexWrap: 'wrap',
        }}
      >
        <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
          <Lock size={18} color="var(--accent)" />
          <strong>Sidro Sef</strong>
          <span className="cat-chip">v{meta.keyVersion} · {entries.length} zapisa</span>
        </div>
        <div style={{ display: 'flex', gap: 8 }}>
          <button type="button" className="btn btn-primary btn-sm" onClick={startNew}>
            <Plus size={14} /> Novi zapis
          </button>
          <button type="button" className="btn btn-sm" onClick={() => lockNow('Sef zaključan.')}>
            Zaključaj
          </button>
        </div>
      </header>

      <div
        style={{
          background: '#fffbeb',
          borderBottom: '1px solid #fde68a',
          padding: '7px 18px',
          fontSize: 12,
          color: '#92400e',
          display: 'flex',
          alignItems: 'center',
          gap: 7,
        }}
      >
        <ShieldAlert size={14} />
        <span>
          Browser ne može isključiti istoriju međuspremnika (brisanje nakon 30 s je najbolji pokušaj). Sef se automatski zaključava 60 s nakon odlaska u pozadinu.
        </span>
      </div>

      <div className="vault-mobile-grid">
        <section style={{ background: '#fff', borderRight: '1px solid var(--border)', padding: 12 }}>
          <input
            className="input-control"
            style={{ width: '100%', marginBottom: 10 }}
            placeholder="Pretraži Sef…"
            value={query}
            onChange={(e) => setQuery(e.target.value)}
          />
          <div style={{ display: 'grid', gap: 6 }}>
            {filtered.map((e) => (
              <button
                key={e.id}
                type="button"
                className={`nav-item ${selectedId === e.id ? 'active' : ''}`}
                style={{ justifyContent: 'space-between', textAlign: 'left', padding: '9px 10px' }}
                onClick={() => selectEntry(e)}
              >
                <div style={{ overflow: 'hidden' }}>
                  <div style={{ fontWeight: 600, fontSize: 13.5 }}>{e.payload.title}</div>
                  <div style={{ fontSize: 11.5, color: 'var(--text-muted)' }}>
                    {e.payload.username || e.payload.url || e.payload.kind}
                  </div>
                </div>
              </button>
            ))}
          </div>
        </section>

        <form onSubmit={handleSave} style={{ padding: 18, maxWidth: 540 }}>
          <h3 style={{ marginTop: 0 }}>{editId ? title || 'Uredi zapis' : 'Novi zapis'}</h3>
          <div style={{ display: 'grid', gap: 10 }}>
            <div className="field-group">
              <label className="field-label">Naslov *</label>
              <input className="input-control" value={title} onChange={(e) => setTitle(e.target.value)} required />
            </div>
            <div className="field-group">
              <label className="field-label">Vrsta</label>
              <select className="select-control" value={kind} onChange={(e) => setKind(e.target.value as WebVaultPayload['kind'])}>
                <option value="password">Lozinka</option>
                <option value="card">Kartica</option>
                <option value="pin">PIN</option>
                <option value="note">Bilješka</option>
              </select>
            </div>
            <div className="field-group">
              <label className="field-label">Korisničko ime / Email</label>
              <div className="inline-form">
                <input className="input-control" style={{ flex: 1 }} value={username} onChange={(e) => setUsername(e.target.value)} />
                <button type="button" className="btn btn-sm" onClick={() => void copyBestEffort(username, 'Korisničko ime')}>
                  <Copy size={13} />
                </button>
              </div>
            </div>
            <div className="field-group">
              <label className="field-label">Tajna / Lozinka</label>
              <div className="inline-form">
                <input
                  type={revealSecret ? 'text' : 'password'}
                  className="input-control"
                  style={{ flex: 1, fontFamily: 'var(--font-mono)' }}
                  value={secret}
                  onChange={(e) => setSecret(e.target.value)}
                />
                <button type="button" className="btn btn-sm" onClick={() => setRevealSecret((v) => !v)}>
                  {revealSecret ? <EyeOff size={13} /> : <Eye size={13} />}
                </button>
                <button type="button" className="btn btn-sm" title="Generiši" onClick={() => setSecret(generateWebPassword(20))}>
                  <RefreshCw size={13} />
                </button>
                <button type="button" className="btn btn-primary btn-sm" onClick={() => void copyBestEffort(secret, 'Tajna')}>
                  <Copy size={13} /> 30s
                </button>
              </div>
            </div>
            <div className="field-group">
              <label className="field-label">PIN</label>
              <input className="input-control" value={pin} onChange={(e) => setPin(e.target.value)} />
            </div>
            <div className="field-group">
              <label className="field-label">URL</label>
              <input className="input-control" value={url} onChange={(e) => setUrl(e.target.value)} />
            </div>
            <div className="field-group">
              <label className="field-label">Napomene</label>
              <textarea className="textarea-control" value={notes} onChange={(e) => setNotes(e.target.value)} />
            </div>
            <div style={{ display: 'flex', gap: 8 }}>
              <button type="submit" className="btn btn-primary">Sačuvaj</button>
              {editId && (
                <button type="button" className="btn" style={{ color: 'var(--danger)' }} onClick={() => void handleDelete()}>
                  <Trash2 size={14} /> Obriši
                </button>
              )}
            </div>
            {statusMsg && <div style={{ fontSize: 12, color: 'var(--accent)' }}>{statusMsg}</div>}
          </div>
        </form>
      </div>
    </div>
  );
}
