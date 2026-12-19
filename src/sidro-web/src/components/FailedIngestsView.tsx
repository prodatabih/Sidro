import { useEffect, useState } from 'react';
import { AlertTriangle, RefreshCw, Trash2 } from 'lucide-react';
import { api } from '../api';
import type { FailedIngestsResponse } from '../types';

interface Props {
  onChanged: () => void;
  onSelectItem: (itemId: string) => void;
  onNotify: (msg: string) => void;
}

export function FailedIngestsView({ onChanged, onSelectItem, onNotify }: Props) {
  const [data, setData] = useState<FailedIngestsResponse | null>(null);

  const load = async () => {
    const res = await api.getFailedIngests();
    setData(res);
  };

  useEffect(() => {
    void load();
  }, []);

  const retryIngest = async (id: string) => {
    try {
      await api.retryFailedIngest(id);
      onNotify('Fajl uspješno obrađen.');
      await load();
      onChanged();
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Ponovni pokušaj nije uspio.');
    }
  };

  const dismissIngest = async (id: string) => {
    await api.dismissFailedIngest(id);
    await load();
    onChanged();
  };

  const retryOcr = async (attId: string) => {
    await api.retryAttachmentOcr(attId);
    onNotify('OCR ponovo pokrenut.');
    await load();
    onChanged();
  };

  const total = (data?.failedIngests.length ?? 0) + (data?.failedOcr.length ?? 0);

  return (
    <div className="page-scroll">
      <h1 className="page-h1">Neuspjeli unosi i OCR</h1>
      <p className="page-sub">
        Ništa se ne gubi tiho — ovdje ostaju nepodržani fajlovi, oštećeni mailovi i prilozi gdje OCR nije uspio.
      </p>

      {data && total === 0 && (
        <div className="empty-state">
          <AlertTriangle size={28} color="var(--success)" />
          <h3>Sve je uredno obrađeno</h3>
          <p>Trenutno nema neuspjelih unosa niti grešaka u OCR obradi.</p>
        </div>
      )}

      {data && data.failedIngests.length > 0 && (
        <div className="settings-section">
          <h2>Neuspjeli fajlovi ({data.failedIngests.length})</h2>
          <div className="settings-list">
            {data.failedIngests.map((f) => (
              <div key={f.id} className="settings-row">
                <div>
                  <div style={{ fontWeight: 600 }}>{f.fileName}</div>
                  <div style={{ fontSize: 12.5, color: 'var(--danger)' }}>{f.reason}</div>
                  <div style={{ fontSize: 11.5, color: 'var(--text-muted)' }}>
                    Izvor: {f.sourceApp} · {new Date(f.createdAt).toLocaleString('bs-BA')}
                  </div>
                </div>
                <div style={{ display: 'flex', gap: 6 }}>
                  <button type="button" className="btn btn-sm" onClick={() => void retryIngest(f.id)}>
                    <RefreshCw size={13} /> Pokušaj ponovo
                  </button>
                  <button type="button" className="btn btn-sm btn-ghost" onClick={() => void dismissIngest(f.id)}>
                    <Trash2 size={14} />
                  </button>
                </div>
              </div>
            ))}
          </div>
        </div>
      )}

      {data && data.failedOcr.length > 0 && (
        <div className="settings-section">
          <h2>Neuspio OCR priloga ({data.failedOcr.length})</h2>
          <div className="settings-list">
            {data.failedOcr.map((o) => (
              <div key={o.attachmentId} className="settings-row">
                <div>
                  <div style={{ fontWeight: 600 }}>
                    {o.fileName}{' '}
                    <button
                      type="button"
                      className="btn btn-ghost btn-sm"
                      onClick={() => onSelectItem(o.itemId)}
                      style={{ color: 'var(--accent)' }}
                    >
                      ({o.itemTitle})
                    </button>
                  </div>
                  <div style={{ fontSize: 12.5, color: 'var(--danger)' }}>{o.reason}</div>
                </div>
                <button type="button" className="btn btn-sm" onClick={() => void retryOcr(o.attachmentId)}>
                  <RefreshCw size={13} /> Pokušaj ponovo
                </button>
              </div>
            ))}
          </div>
        </div>
      )}
    </div>
  );
}
