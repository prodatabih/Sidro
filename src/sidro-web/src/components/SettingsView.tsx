import { useEffect, useState } from 'react';
import { Copy, KeyRound, Lock, Plus, Trash2 } from 'lucide-react';
import { api } from '../api';
import type { Category, PrivacyRule, Status } from '../types';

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
    const [s, r] = await Promise.all([api.getSettings(), api.listPrivacyRules()]);
    setSettings(s);
    setRules(r);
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
    </div>
  );
}
