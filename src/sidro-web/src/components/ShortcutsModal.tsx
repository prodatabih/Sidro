import { X } from 'lucide-react';

interface Props {
  hotkey: string;
  onClose: () => void;
}

export function ShortcutsModal({ hotkey, onClose }: Props) {
  return (
    <div
      role="dialog"
      aria-modal="true"
      aria-label="Kratice i brzi unos"
      onClick={onClose}
      style={{
        position: 'fixed',
        inset: 0,
        zIndex: 70,
        background: 'rgba(15, 23, 42, 0.42)',
        backdropFilter: 'blur(2px)',
        display: 'grid',
        placeItems: 'center',
        padding: 20,
      }}
    >
      <div
        onClick={(e) => e.stopPropagation()}
        style={{
          width: '100%',
          maxWidth: 680,
          maxHeight: '88vh',
          overflowY: 'auto',
          background: '#ffffff',
          borderRadius: 14,
          border: '1px solid var(--border)',
          boxShadow: 'var(--shadow-md)',
          padding: '20px 24px 24px',
        }}
      >
        <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: 14 }}>
          <div>
            <h2 style={{ margin: 0, fontSize: 18, fontWeight: 700 }}>Kratice i brzi unos</h2>
            <p style={{ margin: '2px 0 0', fontSize: 12.5, color: 'var(--text-muted)' }}>
              Pritisni <code>?</code> bilo kad u Sidru da otvoriš ovaj podsjetnik.
            </p>
          </div>
          <button type="button" className="btn btn-ghost btn-sm" onClick={onClose} aria-label="Zatvori">
            <X size={18} />
          </button>
        </div>

        <div style={{ display: 'grid', gap: 16 }}>
          <section>
            <div className="field-label" style={{ marginBottom: 6 }}>Windows i browser</div>
            <div className="settings-list" style={{ marginBottom: 0 }}>
              <div className="settings-row"><span>Globalni brzi unos (bilo gdje u Windowsu)</span><span className="kbd-hint">{hotkey}</span></div>
              <div className="settings-row"><span>Gmail / Outlook Web → pošalji otvoreni mail</span><span className="kbd-hint">Alt+Shift+S</span></div>
              <div className="settings-row"><span>Prevuci mail / PDF kao privatan (bez AI)</span><span className="kbd-hint">Shift + Spusti</span></div>
              <div className="settings-row"><span>Ugasi Sidro na računaru</span><span className="kbd-hint">Desni klik na Sidro · Spusti → Izlaz</span></div>
            </div>
          </section>

          <section>
            <div className="field-label" style={{ marginBottom: 6 }}>Tokeni u liniji brzog unosa</div>
            <div className="settings-list" style={{ marginBottom: 0 }}>
              <div className="settings-row"><span>Kategorija (npr. <code>#računi</code>, <code>#posao</code>)</span><span className="kbd-hint">#naziv</span></div>
              <div className="settings-row"><span>Rok (<code>@danas</code>, <code>@sutra</code>, <code>@petak</code>, <code>@2027-01-15</code>)</span><span className="kbd-hint">@rok</span></div>
              <div className="settings-row"><span>Rok sa satnicom (npr. <code>@petak 14:00</code>)</span><span className="kbd-hint">@rok HH:mm</span></div>
              <div className="settings-row"><span>Prioritet (1 visok, 2 normalan, 3 nizak)</span><span className="kbd-hint">!1 / !2 / !3</span></div>
              <div className="settings-row"><span>Privatna stavka (sakriveno od AI-ja)</span><span className="kbd-hint">!p</span></div>
              <div className="settings-row"><span>Otvori nativni Sef (lozinke, PIN, kartice)</span><span className="kbd-hint">!sef</span></div>
            </div>
          </section>

          <section>
            <div className="field-label" style={{ marginBottom: 6 }}>Tastatura u Sidro Web UI-ju</div>
            <div className="settings-list" style={{ marginBottom: 0 }}>
              <div className="settings-row"><span>Novi brzi unos</span><span className="kbd-hint">n</span></div>
              <div className="settings-row"><span>Fokus na pretragu (npr. <code>racun</code>, <code>dordevic</code>, <code>"tačna fraza"</code>)</span><span className="kbd-hint">/</span></div>
              <div className="settings-row"><span>Sljedeća / prethodna stavka u listi</span><span className="kbd-hint">j / k</span></div>
              <div className="settings-row"><span>Zatvori panel detalja ili dijalog</span><span className="kbd-hint">Esc</span></div>
            </div>
          </section>
        </div>
      </div>
    </div>
  );
}
