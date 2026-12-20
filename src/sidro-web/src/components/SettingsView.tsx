import { useEffect, useState } from 'react';
import {
  Bot,
  Cloud,
  Copy,
  Download,
  HardDrive,
  KeyRound,
  Lock,
  Plus,
  RefreshCw,
  RotateCcw,
  ShieldCheck,
  Smartphone,
  Sparkles,
  Trash2,
} from 'lucide-react';
import { api } from '../api';
import type {
  AiConnection,
  AuditLogEntry,
  BackupsListResponse,
  Category,
  ConflictEntry,
  CreatedAiConnectionResponse,
  PairedDevice,
  PrivacyRule,
  Status,
  SyncStatus,
} from '../types';

interface Props {
  categories: Category[];
  statuses: Status[];
  onReferenceChanged: () => Promise<void>;
  onNotify: (msg: string) => void;
}

export function SettingsView({ categories, statuses, onReferenceChanged, onNotify }: Props) {
  const [settings, setSettings] = useState<Record<string, string>>({});
  const [rules, setRules] = useState<PrivacyRule[]>([]);
  const [extKey, setExtKey] = useState<string | null>(null);
  const [aiConns, setAiConns] = useState<AiConnection[]>([]);
  const [auditEntries, setAuditEntries] = useState<AuditLogEntry[]>([]);
  const [newConnName, setNewConnName] = useState('');
  const [newConnWrite, setNewConnWrite] = useState(false);
  const [createdMcp, setCreatedMcp] = useState<CreatedAiConnectionResponse | null>(null);

  // Phase 7: Sync, Devices & Conflicts
  const [syncStatus, setSyncStatus] = useState<SyncStatus | null>(null);
  const [syncUrlInput, setSyncUrlInput] = useState('');
  const [syncTokenInput, setSyncTokenInput] = useState('');
  const [syncingNow, setSyncingNow] = useState(false);
  const [devices, setDevices] = useState<PairedDevice[]>([]);
  const [newDeviceName, setNewDeviceName] = useState('');
  const [newDevicePlatform, setNewDevicePlatform] = useState('desktop');
  const [pairedToken, setPairedToken] = useState<{ name: string; token: string } | null>(null);
  const [conflicts, setConflicts] = useState<ConflictEntry[]>([]);

  // Phase 10: Backups & Auto-Triage
  const [backups, setBackups] = useState<BackupsListResponse | null>(null);
  const [runningBackup, setRunningBackup] = useState(false);

  // New category form
  const [catName, setCatName] = useState('');
  const [catColor, setCatColor] = useState('#0D9488');
  const [catAllowAi, setCatAllowAi] = useState(true);

  // New status form
  const [stName, setStName] = useState('');
  const [stColor, setStColor] = useState('#4A5568');
  const [stClosed, setStClosed] = useState(false);

  // New privacy rule form
  const [ruleType, setRuleType] = useState<PrivacyRule['matchType']>('sender_domain');
  const [rulePattern, setRulePattern] = useState('');
  const [ruleAccess, setRuleAccess] = useState<'allow' | 'deny'>('deny');

  const loadExtra = async () => {
    const [s, r, c, a, ss, d, cf, bk] = await Promise.all([
      api.getSettings(),
      api.listPrivacyRules(),
      api.listAiConnections(),
      api.getAuditLog(30),
      api.getSyncStatus(),
      api.listDevices(),
      api.listConflicts(),
      api.listBackups(),
    ]);
    setSettings(s);
    setRules(r);
    setAiConns(c);
    setAuditEntries(a);
    setSyncStatus(ss);
    setSyncUrlInput(ss.serverUrl ?? '');
    setDevices(d);
    setConflicts(cf);
    setBackups(bk);
  };

  useEffect(() => {
    void loadExtra();
  }, []);

  const handleSaveSettings = async (e: React.FormEvent) => {
    e.preventDefault();
    try {
      const saved = await api.saveSettings(settings);
      setSettings(saved);
      onNotify('Postavke sačuvane.');
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Greška pri snimanju postavki.');
    }
  };

  const handleAddCategory = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!catName.trim()) return;
    await api.createCategory({ name: catName.trim(), color: catColor, allowAi: catAllowAi });
    setCatName('');
    await onReferenceChanged();
    onNotify('Kategorija dodana.');
  };

  const handleAddStatus = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!stName.trim()) return;
    await api.createStatus({
      name: stName.trim(),
      color: stColor,
      isDefault: false,
      isClosed: stClosed,
      sortOrder: statuses.length,
    });
    setStName('');
    setStClosed(false);
    await onReferenceChanged();
    onNotify('Status dodan.');
  };

  const handleAddRule = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!rulePattern.trim()) return;
    await api.createPrivacyRule({ matchType: ruleType, pattern: rulePattern.trim(), aiAccess: ruleAccess });
    setRulePattern('');
    await loadExtra();
    onNotify('Pravilo privatnosti dodano.');
  };

  const handleRotateExtKey = async () => {
    const res = await api.rotateExtensionKey();
    setExtKey(res.key);
    onNotify('Novi ključ za ekstenziju je generisan.');
  };

  return (
    <div className="page-scroll">
      <h1 className="page-h1">Postavke</h1>
      <p className="page-sub">
        Kategorije, statusi, pravila privatnosti i lokalne opcije na laptopu (Standalone mod).
      </p>

      {/* Local settings */}
      <form className="settings-section" onSubmit={handleSaveSettings}>
        <h2>Lokalne postavke i nadzirani folder</h2>
        <div style={{ display: 'grid', gap: 12, marginBottom: 14 }}>
          <div className="field-group">
            <label className="field-label" htmlFor="set-hotkey">
              Globalna prečica za brzi unos (aktivira se odmah bez ponovnog pokretanja)
            </label>
            <div className="inline-form">
              <input
                id="set-hotkey"
                className="input-control"
                style={{ flex: 1, minWidth: 200 }}
                value={settings.hotkey ?? 'Ctrl+Alt+Space'}
                onChange={(e) => setSettings({ ...settings, hotkey: e.target.value })}
                onKeyDown={(e) => {
                  // Allow pressing a modifier + key directly inside the field to record the shortcut
                  const key = e.key;
                  if (key === 'Tab' || key === 'Backspace' || key === 'Delete' || key === 'Enter') return;
                  if (key === 'Control' || key === 'Alt' || key === 'Shift' || key === 'Meta') return;
                  if (!e.ctrlKey && !e.altKey && !e.shiftKey) return;
                  e.preventDefault();
                  const parts: string[] = [];
                  if (e.ctrlKey) parts.push('Ctrl');
                  if (e.altKey) parts.push('Alt');
                  if (e.shiftKey) parts.push('Shift');
                  const keyName =
                    key === ' '
                      ? 'Space'
                      : key.length === 1
                        ? key.toUpperCase()
                        : /^F([1-9]|1[0-2])$/i.test(key)
                          ? key.toUpperCase()
                          : '';
                  if (keyName) {
                    setSettings({ ...settings, hotkey: [...parts, keyName].join('+') });
                  }
                }}
              />
              <span style={{ fontSize: 12, color: 'var(--text-muted)' }}>
                Klikni u polje i pritisni kombinaciju (npr. Ctrl+Alt+S ili Ctrl+Alt+Space)
              </span>
            </div>
          </div>

          <div className="field-group">
            <label className="field-label" htmlFor="set-watched">
              Nadzirani folder (svaki .eml, .msg ili .pdf snimljen ovdje automatski ulazi u Sidro)
            </label>
            <input
              id="set-watched"
              className="input-control"
              value={settings.watched_folder ?? ''}
              onChange={(e) => setSettings({ ...settings, watched_folder: e.target.value })}
            />
          </div>

          <label style={{ display: 'flex', alignItems: 'center', gap: 8, fontSize: 13 }}>
            <input
              type="checkbox"
              checked={(settings.watched_folder_enabled ?? 'true') === 'true'}
              onChange={(e) =>
                setSettings({ ...settings, watched_folder_enabled: e.target.checked ? 'true' : 'false' })
              }
            />
            Automatski prati nadzirani folder
          </label>

          <div className="detail-grid">
            <div className="field-group">
              <label className="field-label" htmlFor="set-ai-manual">Podrazumijevano AI (ručni unos)</label>
              <select
                id="set-ai-manual"
                className="select-control"
                value={settings.ai_default_manual ?? 'allow'}
                onChange={(e) => setSettings({ ...settings, ai_default_manual: e.target.value })}
              >
                <option value="allow">Dozvoljeno</option>
                <option value="deny">Blokirano</option>
              </select>
            </div>
            <div className="field-group">
              <label className="field-label" htmlFor="set-ai-email">Podrazumijevano AI (mailovi)</label>
              <select
                id="set-ai-email"
                className="select-control"
                value={settings.ai_default_email ?? 'allow'}
                onChange={(e) => setSettings({ ...settings, ai_default_email: e.target.value })}
              >
                <option value="allow">Dozvoljeno</option>
                <option value="deny">Blokirano</option>
              </select>
            </div>
          </div>
        </div>
        <button type="submit" className="btn btn-primary">
          Sačuvaj postavke
        </button>
      </form>

      {/* Categories */}
      <div className="settings-section">
        <h2>Kategorije</h2>
        <div className="settings-list">
          {categories.map((c) => (
            <div key={c.id} className="settings-row">
              <div style={{ display: 'flex', alignItems: 'center', gap: 9 }}>
                <span className="nav-dot" style={{ background: c.color, width: 10, height: 10 }} />
                <strong>{c.name}</strong>
                {!c.allowAi && (
                  <span className="private-chip">
                    <Lock size={11} /> Bez AI
                  </span>
                )}
              </div>
              <div style={{ display: 'flex', gap: 6 }}>
                <button
                  type="button"
                  className="btn btn-sm"
                  onClick={async () => {
                    await api.updateCategory(c.id, { allowAi: !c.allowAi });
                    await onReferenceChanged();
                  }}
                >
                  {c.allowAi ? 'Zabrani AI' : 'Dozvoli AI'}
                </button>
                <button
                  type="button"
                  className="btn btn-sm btn-ghost"
                  onClick={async () => {
                    await api.deleteCategory(c.id);
                    await onReferenceChanged();
                    onNotify('Kategorija uklonjena.');
                  }}
                >
                  <Trash2 size={14} />
                </button>
              </div>
            </div>
          ))}
        </div>

        <form onSubmit={handleAddCategory} className="inline-form">
          <input
            className="input-control"
            placeholder="Nova kategorija…"
            value={catName}
            onChange={(e) => setCatName(e.target.value)}
          />
          <input
            type="color"
            value={catColor}
            onChange={(e) => setCatColor(e.target.value)}
            style={{ width: 34, height: 32, border: 'none', background: 'none', padding: 0 }}
          />
          <label style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 12.5 }}>
            <input
              type="checkbox"
              checked={catAllowAi}
              onChange={(e) => setCatAllowAi(e.target.checked)}
            />
            Dozvoli AI
          </label>
          <button type="submit" className="btn btn-sm btn-primary">
            <Plus size={14} /> Dodaj
          </button>
        </form>
      </div>

      {/* Statuses */}
      <div className="settings-section">
        <h2>Statusi</h2>
        <div className="settings-list">
          {statuses.map((s) => (
            <div key={s.id} className="settings-row">
              <div style={{ display: 'flex', alignItems: 'center', gap: 9 }}>
                <span className="nav-dot" style={{ background: s.color, width: 10, height: 10 }} />
                <strong>{s.name}</strong>
                {s.isDefault && <span className="cat-chip">Podrazumijevani</span>}
                {s.isClosed && <span className="cat-chip">Zatvara stavku</span>}
              </div>
              {!s.isDefault && (
                <button
                  type="button"
                  className="btn btn-sm btn-ghost"
                  onClick={async () => {
                    try {
                      await api.deleteStatus(s.id);
                      await onReferenceChanged();
                    } catch (err) {
                      onNotify(err instanceof Error ? err.message : 'Status se koristi.');
                    }
                  }}
                >
                  <Trash2 size={14} />
                </button>
              )}
            </div>
          ))}
        </div>

        <form onSubmit={handleAddStatus} className="inline-form">
          <input
            className="input-control"
            placeholder="Novi status…"
            value={stName}
            onChange={(e) => setStName(e.target.value)}
          />
          <input
            type="color"
            value={stColor}
            onChange={(e) => setStColor(e.target.value)}
            style={{ width: 34, height: 32, border: 'none', background: 'none', padding: 0 }}
          />
          <label style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 12.5 }}>
            <input
              type="checkbox"
              checked={stClosed}
              onChange={(e) => setStClosed(e.target.checked)}
            />
            Zatvara stavku
          </label>
          <button type="submit" className="btn btn-sm btn-primary">
            <Plus size={14} /> Dodaj
          </button>
        </form>
      </div>

      {/* Privacy Rules */}
      <div className="settings-section">
        <h2>Pravila privatnosti prema AI-ju</h2>
        <p style={{ margin: '0 0 12px', fontSize: 12.5, color: 'var(--text-muted)' }}>
          Pravila se primjenjuju automatski u trenutku unosa maila (prvo pravilo koje odgovara pobjeđuje).
        </p>
        <div className="settings-list">
          {rules.length === 0 && (
            <div style={{ fontSize: 13, color: 'var(--text-muted)' }}>Još nema definisanih pravila.</div>
          )}
          {rules.map((r) => (
            <div key={r.id} className="settings-row">
              <div>
                <span className="cat-chip" style={{ marginRight: 8 }}>{r.matchType}</span>
                <code>{r.pattern}</code>
                <span style={{ marginLeft: 8, fontSize: 12, color: r.aiAccess === 'deny' ? 'var(--danger)' : 'var(--success)' }}>
                  → {r.aiAccess === 'deny' ? 'Blokiraj AI' : 'Dozvoli AI'}
                </span>
              </div>
              <button
                type="button"
                className="btn btn-sm btn-ghost"
                onClick={async () => {
                  await api.deletePrivacyRule(r.id);
                  await loadExtra();
                }}
              >
                <Trash2 size={14} />
              </button>
            </div>
          ))}
        </div>

        <form onSubmit={handleAddRule} className="inline-form">
          <select
            className="select-control"
            value={ruleType}
            onChange={(e) => setRuleType(e.target.value as PrivacyRule['matchType'])}
          >
            <option value="sender_domain">Domena pošiljaoca</option>
            <option value="sender_email">Email pošiljaoca</option>
            <option value="subject_contains">Naslov sadrži</option>
          </select>
          <input
            className="input-control"
            placeholder="npr. banka.ba ili plata"
            value={rulePattern}
            onChange={(e) => setRulePattern(e.target.value)}
          />
          <select
            className="select-control"
            value={ruleAccess}
            onChange={(e) => setRuleAccess(e.target.value as 'allow' | 'deny')}
          >
            <option value="deny">Blokiraj AI</option>
            <option value="allow">Dozvoli AI</option>
          </select>
          <button type="submit" className="btn btn-sm btn-primary">
            <Plus size={14} /> Dodaj
          </button>
        </form>
      </div>

      {/* Browser extension pairing */}
      <div className="settings-section">
        <h2>Uparivanje Chrome / Edge ekstenzije</h2>
        <p style={{ margin: '0 0 12px', fontSize: 12.5, color: 'var(--text-muted)' }}>
          Generiši jednokratno prikazani ključ za povezivanje ekstenzije (Gmail / Outlook Web) sa lokalnim Sidro API-jem.
        </p>
        <div className="inline-form">
          <button type="button" className="btn" onClick={handleRotateExtKey}>
            <KeyRound size={14} /> Generiši ključ ekstenzije
          </button>
          {extKey && (
            <>
              <code
                style={{
                  fontFamily: 'var(--font-mono)',
                  fontSize: 12,
                  background: 'var(--bg-surface-subtle)',
                  padding: '6px 10px',
                  borderRadius: 6,
                  border: '1px solid var(--border)',
                }}
              >
                {extKey}
              </code>
              <button
                type="button"
                className="btn btn-sm"
                onClick={() => {
                  void navigator.clipboard.writeText(extKey);
                  onNotify('Ključ kopiran.');
                }}
              >
                <Copy size={13} /> Kopiraj
              </button>
            </>
          )}
        </div>
      </div>

      {/* AI / MCP Connections (Phase 5) */}
      <div className="settings-section">
        <h2 style={{ display: 'flex', alignItems: 'center', gap: 7 }}>
          <Bot size={16} color="var(--accent)" /> AI / MCP konekcije
        </h2>
        <p style={{ margin: '0 0 12px', fontSize: 12.5, color: 'var(--text-muted)' }}>
          Endpoint za AI klijente (Claude Desktop, Cursor i sl.):{' '}
          <code>{window.location.origin}/mcp</code> (Streamable HTTP, Bearer token, 60 poziva/min, važi 90 dana).
          Novi token po defaultu dobija <code>read, capture, propose</code> — bez direktnih izmjena dok ne uključiš <code>write</code>.
        </p>

        <form
          className="inline-form"
          style={{ marginBottom: 14 }}
          onSubmit={async (e) => {
            e.preventDefault();
            if (!newConnName.trim()) return;
            try {
              const created = await api.createAiConnection({
                name: newConnName.trim(),
                allowWrite: newConnWrite,
              });
              setCreatedMcp(created);
              setNewConnName('');
              setNewConnWrite(false);
              await loadExtra();
              onNotify('MCP token generisan — sačuvaj ga odmah, prikazuje se samo jednom.');
            } catch (err) {
              onNotify(err instanceof Error ? err.message : 'Greška pri kreiranju tokena.');
            }
          }}
        >
          <input
            className="input-control"
            placeholder="Naziv AI klijenta (npr. Claude Desktop)…"
            value={newConnName}
            onChange={(e) => setNewConnName(e.target.value)}
            style={{ flex: 1, minWidth: 200 }}
          />
          <label style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 12.5 }}>
            <input
              type="checkbox"
              checked={newConnWrite}
              onChange={(e) => setNewConnWrite(e.target.checked)}
            />
            Dozvoli direktne izmjene (write)
          </label>
          <button type="submit" className="btn btn-sm btn-primary">
            <Plus size={14} /> Novi MCP token
          </button>
        </form>

        {createdMcp && (
          <div className="proposal-card" style={{ marginBottom: 14 }}>
            <div style={{ fontSize: 12.5, fontWeight: 600, marginBottom: 6 }}>
              Token za “{createdMcp.connection.name}” (prikazuje se SAMO JEDNOM):
            </div>
            <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
              <code
                style={{
                  fontFamily: 'var(--font-mono)',
                  fontSize: 11.5,
                  background: '#fff',
                  padding: '6px 10px',
                  borderRadius: 6,
                  border: '1px solid var(--border)',
                  wordBreak: 'break-all',
                }}
              >
                {createdMcp.token}
              </code>
              <button
                type="button"
                className="btn btn-sm btn-primary"
                onClick={() => {
                  void navigator.clipboard.writeText(createdMcp.token);
                  onNotify('MCP token kopiran.');
                }}
              >
                <Copy size={13} /> Kopiraj token
              </button>
            </div>
          </div>
        )}

        <div className="settings-list">
          {aiConns.length === 0 && (
            <div style={{ fontSize: 13, color: 'var(--text-muted)' }}>
              Nema kreiranih MCP tokena. Sidro radi potpuno i bez AI klijenta.
            </div>
          )}
          {aiConns.map((conn) => (
            <div key={conn.id} className="settings-row">
              <div>
                <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
                  <strong>{conn.name}</strong>
                  {conn.isActive ? (
                    <span className="cat-chip">{conn.scopes.join(', ')}</span>
                  ) : (
                    <span className="private-chip">Opozvan / Istekao</span>
                  )}
                </div>
                <div style={{ fontSize: 11.5, color: 'var(--text-muted)', marginTop: 2 }}>
                  Važi do: {new Date(conn.expiresAt).toLocaleDateString('bs-BA')}
                  {conn.lastUsedAt
                    ? ` · Zadnja upotreba: ${new Date(conn.lastUsedAt).toLocaleString('bs-BA')}`
                    : ' · Nije još korišten'}
                </div>
              </div>
              {conn.isActive && (
                <div style={{ display: 'flex', gap: 6 }}>
                  <button
                    type="button"
                    className="btn btn-sm"
                    onClick={async () => {
                      await api.updateAiConnection(conn.id, !conn.allowWrite);
                      await loadExtra();
                      onNotify(conn.allowWrite ? 'Dozvola write isključena.' : 'Dozvola write uključena.');
                    }}
                  >
                    {conn.allowWrite ? 'Isključi write' : 'Uključi write'}
                  </button>
                  <button
                    type="button"
                    className="btn btn-sm btn-ghost"
                    title="Opozovi token"
                    onClick={async () => {
                      await api.revokeAiConnection(conn.id);
                      await loadExtra();
                      onNotify('MCP token opozvan.');
                    }}
                  >
                    <Trash2 size={14} />
                  </button>
                </div>
              )}
            </div>
          ))}
        </div>
      </div>

      {/* Audit Log (Zero content) */}
      <div className="settings-section">
        <h2 style={{ display: 'flex', alignItems: 'center', gap: 7 }}>
          <ShieldCheck size={16} color="var(--accent)" /> Dnevnik AI i sigurnosnih događaja
        </h2>
        <p style={{ margin: '0 0 12px', fontSize: 12.5, color: 'var(--text-muted)' }}>
          Bilježi pozive MCP alata, izdavanje tokena i otključavanja Sefa — bez ikakvog sadržaja stavki ili tajni.
        </p>
        <div className="settings-list">
          {auditEntries.length === 0 && (
            <div style={{ fontSize: 13, color: 'var(--text-muted)' }}>Još nema zabilježenih događaja.</div>
          )}
          {auditEntries.map((entry) => (
            <div key={entry.id} className="settings-row" style={{ fontSize: 12.5 }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
                <span className="cat-chip">{entry.eventType}</span>
                <strong>{entry.detail ?? '—'}</strong>
                <span style={{ color: 'var(--text-muted)' }}>({entry.actor})</span>
                {entry.targetId && (
                  <code style={{ fontSize: 11, color: 'var(--text-muted)' }}>{entry.targetId.slice(0, 12)}…</code>
                )}
              </div>
              <span style={{ fontSize: 11.5, color: 'var(--text-muted)', whiteSpace: 'nowrap' }}>
                {new Date(entry.timestamp).toLocaleString('bs-BA')}
              </span>
            </div>
          ))}
        </div>
      </div>

      {/* Phase 10: Backup, Restore & Readable Export */}
      <div className="settings-section">
        <h2 style={{ display: 'flex', alignItems: 'center', gap: 7 }}>
          <HardDrive size={16} color="var(--accent)" /> Backup, vraćanje i čitljivi izvoz
        </h2>
        <p style={{ margin: '0 0 12px', fontSize: 12.5, color: 'var(--text-muted)' }}>
          Automatski dnevni backup snima obje baze (<code>sidro.db</code> i <code>sidro-vault.db</code>) + priloge
          (čuva 14 dnevnih i 8 sedmičnih kopija). Preporuka: postavi folder koji se sinhronizuje (npr. OneDrive ili Google Drive).
        </p>

        <form className="inline-form" style={{ marginBottom: 12 }} onSubmit={handleSaveSettings}>
          <input
            className="input-control"
            style={{ flex: 1, minWidth: 220 }}
            placeholder={backups?.folder ?? 'Folder za backup…'}
            value={settings.backup_folder ?? backups?.folder ?? ''}
            onChange={(e) => setSettings({ ...settings, backup_folder: e.target.value })}
          />
          <label style={{ display: 'flex', alignItems: 'center', gap: 5, fontSize: 12.5 }}>
            <input
              type="checkbox"
              checked={(settings.backup_enabled ?? 'true') === 'true'}
              onChange={(e) => setSettings({ ...settings, backup_enabled: e.target.checked ? 'true' : 'false' })}
            />
            Automatski dnevni backup
          </label>
          <button type="submit" className="btn btn-sm">Sačuvaj putanju</button>
        </form>

        <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', marginBottom: 14 }}>
          <button
            type="button"
            className="btn btn-primary btn-sm"
            disabled={runningBackup}
            onClick={async () => {
              setRunningBackup(true);
              try {
                const res = await api.createBackup();
                await loadExtra();
                onNotify(`Backup napravljen (${res.snapshot.id}).`);
              } catch (err) {
                onNotify(err instanceof Error ? err.message : 'Backup nije uspio.');
              } finally {
                setRunningBackup(false);
              }
            }}
          >
            <HardDrive size={14} /> {runningBackup ? 'Pravim backup…' : 'Napravi backup odmah'}
          </button>

          <a className="btn btn-sm" href={api.exportZipUrl()} download>
            <Download size={14} /> Čitljivi izvoz (.zip — JSON + prilozi)
          </a>
        </div>

        <div className="settings-list">
          {(!backups || backups.snapshots.length === 0) && (
            <div style={{ fontSize: 13, color: 'var(--text-muted)' }}>Još nema snimljenih backup kopija.</div>
          )}
          {backups?.snapshots.map((snap) => (
            <div key={snap.id} className="settings-row">
              <div>
                <strong>{snap.id}</strong>
                <span className="cat-chip" style={{ marginLeft: 8 }}>
                  {(snap.sizeBytes / 1024).toFixed(0)} KB
                </span>
                {snap.hasVaultDb && <span className="cat-chip" style={{ marginLeft: 6 }}>+ Sef</span>}
                <div style={{ fontSize: 11.5, color: 'var(--text-muted)', marginTop: 2 }}>
                  {new Date(snap.createdAt).toLocaleString('bs-BA')}
                </div>
              </div>
              <button
                type="button"
                className="btn btn-sm"
                onClick={async () => {
                  if (!window.confirm(`Vratiti bazu na backup kopiju "${snap.id}"?`)) return;
                  try {
                    const r = await api.restoreBackup(snap.id);
                    await onReferenceChanged();
                    onNotify(`Vraćen backup ${r.snapshotId} (${r.itemsCount} stavki).`);
                  } catch (err) {
                    onNotify(err instanceof Error ? err.message : 'Vraćanje nije uspjelo.');
                  }
                }}
              >
                <RotateCcw size={13} /> Vrati
              </button>
            </div>
          ))}
        </div>
      </div>

      {/* Phase 7: Sync, Paired Devices & Conflict Log */}
      <div className="settings-section">
        <h2 style={{ display: 'flex', alignItems: 'center', gap: 7 }}>
          <Cloud size={16} color="var(--accent)" /> Sinhronizacija, uređaji i konflikti
        </h2>

        {syncStatus && (
          <div className="email-meta-card" style={{ marginBottom: 12 }}>
            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap', gap: 8 }}>
              <div>
                <strong>Režim: {syncStatus.mode}</strong> · Redni broj (seq): <code>{syncStatus.lastPullSeq}</code> · Čeka
                slanje: <strong>{syncStatus.pendingChanges}</strong> · Nedostaje priloga: <strong>{syncStatus.missingBlobs}</strong>
              </div>
              {syncStatus.enabled && (
                <button
                  type="button"
                  className="btn btn-primary btn-sm"
                  disabled={syncingNow}
                  onClick={async () => {
                    setSyncingNow(true);
                    try {
                      const s = await api.syncNow();
                      await Promise.all([loadExtra(), onReferenceChanged()]);
                      onNotify(`Sinhronizovano: poslano ${s.pushedAccepted}, preuzeto ${s.pulledApplied}.`);
                    } catch (err) {
                      onNotify(err instanceof Error ? err.message : 'Greška sinhronizacije.');
                    } finally {
                      setSyncingNow(false);
                    }
                  }}
                >
                  <RefreshCw size={13} /> {syncingNow ? 'Sinhronizacija…' : 'Sinhronizuj sada'}
                </button>
              )}
            </div>
            <div style={{ fontSize: 12, color: 'var(--text-muted)' }}>
              Zadnja sinhronizacija:{' '}
              {syncStatus.lastSyncAt ? new Date(syncStatus.lastSyncAt).toLocaleString('bs-BA') : 'Nikad'}
              {syncStatus.lastError ? ` · Greška: ${syncStatus.lastError}` : ''}
            </div>
          </div>
        )}

        <form
          className="inline-form"
          style={{ marginBottom: 14 }}
          onSubmit={async (e) => {
            e.preventDefault();
            try {
              await api.configureSync(syncUrlInput.trim(), syncTokenInput.trim() || undefined);
              setSyncTokenInput('');
              await loadExtra();
              onNotify('Podešavanja sinhronizacije sačuvana.');
            } catch (err) {
              onNotify(err instanceof Error ? err.message : 'Greška pri snimanju sync postavki.');
            }
          }}
        >
          <input
            className="input-control"
            style={{ flex: 1, minWidth: 200 }}
            placeholder="Adresa Sidro servera (npr. https://sidro.tvojadomena.ba)"
            value={syncUrlInput}
            onChange={(e) => setSyncUrlInput(e.target.value)}
          />
          <input
            type="password"
            className="input-control"
            style={{ flex: 1, minWidth: 180 }}
            placeholder="Token uređaja (sidro_dev_...)"
            value={syncTokenInput}
            onChange={(e) => setSyncTokenInput(e.target.value)}
          />
          <button type="submit" className="btn btn-sm btn-primary">Poveži server</button>
        </form>

        <h3 style={{ fontSize: 13.5, margin: '12px 0 8px', display: 'flex', alignItems: 'center', gap: 6 }}>
          <Smartphone size={14} /> Upareni uređaji (na serveru)
        </h3>
        <form
          className="inline-form"
          style={{ marginBottom: 10 }}
          onSubmit={async (e) => {
            e.preventDefault();
            if (!newDeviceName.trim()) return;
            const res = await api.pairDevice(newDeviceName.trim(), newDevicePlatform);
            setPairedToken({ name: res.device.name, token: res.deviceToken });
            setNewDeviceName('');
            await loadExtra();
            onNotify('Uređaj uparen — kopiraj token odmah.');
          }}
        >
          <input
            className="input-control"
            placeholder="Naziv uređaja (npr. Laptop, Android)…"
            value={newDeviceName}
            onChange={(e) => setNewDeviceName(e.target.value)}
          />
          <select className="select-control" value={newDevicePlatform} onChange={(e) => setNewDevicePlatform(e.target.value)}>
            <option value="desktop">Laptop / Desktop</option>
            <option value="android">Android mobitel</option>
          </select>
          <button type="submit" className="btn btn-sm btn-primary">
            <Plus size={14} /> Upari uređaj
          </button>
        </form>

        {pairedToken && (
          <div className="proposal-card" style={{ marginBottom: 10 }}>
            <div style={{ fontSize: 12.5, fontWeight: 600, marginBottom: 6 }}>
              Token za uređaj “{pairedToken.name}” (prikazuje se SAMO JEDNOM):
            </div>
            <div style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap' }}>
              <code style={{ fontFamily: 'var(--font-mono)', fontSize: 11.5, background: '#fff', padding: '5px 8px', borderRadius: 6, border: '1px solid var(--border)', wordBreak: 'break-all' }}>
                {pairedToken.token}
              </code>
              <button
                type="button"
                className="btn btn-sm btn-primary"
                onClick={() => {
                  void navigator.clipboard.writeText(pairedToken.token);
                  onNotify('Token uređaja kopiran.');
                }}
              >
                <Copy size={13} /> Kopiraj
              </button>
            </div>
          </div>
        )}

        <div className="settings-list">
          {devices.map((d) => (
            <div key={d.id} className="settings-row">
              <div>
                <strong>{d.name}</strong> <span className="cat-chip">{d.platform}</span>{' '}
                {!d.isActive && <span className="private-chip">Opozvan</span>}
                <div style={{ fontSize: 11.5, color: 'var(--text-muted)' }}>
                  seq: {d.lastPullSeq} · Zadnji kontakt: {d.lastSeenAt ? new Date(d.lastSeenAt).toLocaleString('bs-BA') : 'Nikad'}
                </div>
              </div>
              {d.isActive && (
                <button
                  type="button"
                  className="btn btn-sm btn-ghost"
                  onClick={async () => {
                    await api.revokeDevice(d.id);
                    await loadExtra();
                    onNotify('Uređaj opozvan.');
                  }}
                >
                  <Trash2 size={14} />
                </button>
              )}
            </div>
          ))}
        </div>

        {conflicts.length > 0 && (
          <>
            <h3 style={{ fontSize: 13.5, margin: '14px 0 8px' }}>Dnevnik konflikata ({conflicts.length})</h3>
            <div className="settings-list">
              {conflicts.map((cf) => (
                <div key={cf.id} className="settings-row">
                  <div>
                    <span className="cat-chip">{cf.tableName}</span> <code>{cf.rowId.slice(0, 12)}…</code>
                    <div style={{ fontSize: 11.5, color: 'var(--text-muted)', marginTop: 2 }}>
                      Pobijedio: {cf.winnerDevice} · Izgubio: {cf.loserDevice} · {new Date(cf.createdAt).toLocaleString('bs-BA')}
                    </div>
                  </div>
                  {cf.restoredAt ? (
                    <span className="cat-chip">Vraćeno</span>
                  ) : (
                    <button
                      type="button"
                      className="btn btn-sm"
                      onClick={async () => {
                        await api.restoreConflict(cf.id);
                        await Promise.all([loadExtra(), onReferenceChanged()]);
                        onNotify('Gubitnička verzija je vraćena.');
                      }}
                    >
                      <RotateCcw size={13} /> Vrati verziju
                    </button>
                  )}
                </div>
              ))}
            </div>
          </>
        )}
      </div>

      {/* Phase 10: Optional Automatic AI Triage (disabled by default) */}
      <form className="settings-section" onSubmit={handleSaveSettings}>
        <h2 style={{ display: 'flex', alignItems: 'center', gap: 7 }}>
          <Sparkles size={16} color="var(--accent)" /> Automatska AI trijaža (opcionalno)
        </h2>
        <p style={{ margin: '0 0 12px', fontSize: 12.5, color: 'var(--text-muted)' }}>
          Isključeno po defaultu. Kada uključiš, nove dozvoljene stavke (<code>ai_access = allow</code>) automatski dobijaju
          AI prijedlog preko bilo kojeg OpenAI-kompatibilnog ili lokalnog Ollama/LM Studio API-ja.
        </p>
        <div style={{ display: 'grid', gap: 10, marginBottom: 12 }}>
          <label style={{ display: 'flex', alignItems: 'center', gap: 8, fontSize: 13 }}>
            <input
              type="checkbox"
              checked={(settings.auto_triage_enabled ?? 'false') === 'true'}
              onChange={(e) => setSettings({ ...settings, auto_triage_enabled: e.target.checked ? 'true' : 'false' })}
            />
            Omogući automatsku pozadinsku trijažu
          </label>
          <div className="detail-grid">
            <div className="field-group">
              <label className="field-label">API adresa (OpenAI format)</label>
              <input
                className="input-control"
                placeholder="http://127.0.0.1:11434/v1 ili https://api.openai.com/v1"
                value={settings.auto_triage_url ?? ''}
                onChange={(e) => setSettings({ ...settings, auto_triage_url: e.target.value })}
              />
            </div>
            <div className="field-group">
              <label className="field-label">Model</label>
              <input
                className="input-control"
                placeholder="npr. llama3.2 ili gpt-4o-mini"
                value={settings.auto_triage_model ?? ''}
                onChange={(e) => setSettings({ ...settings, auto_triage_model: e.target.value })}
              />
            </div>
          </div>
          <div className="field-group">
            <label className="field-label">
              API ključ {settings.auto_triage_has_key === 'true' ? '(već sačuvan — ostavi prazno da ostane isti)' : '(opcionalno za lokalne modele)'}
            </label>
            <input
              type="password"
              className="input-control"
              placeholder="sk-..."
              value={settings.auto_triage_api_key ?? ''}
              onChange={(e) => setSettings({ ...settings, auto_triage_api_key: e.target.value })}
            />
          </div>
        </div>
        <button type="submit" className="btn btn-primary btn-sm">Sačuvaj postavke trijaže</button>
      </form>
    </div>
  );
}
