import { useEffect, useMemo, useState } from 'react';
import {
  Check,
  Download,
  ExternalLink,
  Eye,
  FileText,
  Lock,
  Mail,
  Plus,
  RefreshCw,
  Shield,
  Sparkles,
  Trash2,
  X,
} from 'lucide-react';
import { api } from '../api';
import type { Category, ItemDetail as ItemDetailType, ProposedSubtask, Status } from '../types';

interface Props {
  item: ItemDetailType;
  statuses: Status[];
  categories: Category[];
  onUpdated: (item: ItemDetailType) => void;
  onDeleted: (id: string) => void;
  onClose: () => void;
  onNotify: (msg: string) => void;
}

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

function parseJsonArray<T>(raw: string | undefined | null): T[] {
  if (!raw) return [];
  try {
    const parsed = JSON.parse(raw);
    return Array.isArray(parsed) ? (parsed as T[]) : [];
  } catch {
    return [];
  }
}

export function ItemDetail({
  item,
  statuses,
  categories,
  onUpdated,
  onDeleted,
  onClose,
  onNotify,
}: Props) {
  const [title, setTitle] = useState(item.title);
  const [body, setBody] = useState(item.body);
  const [newSubtask, setNewSubtask] = useState('');
  const [saving, setSaving] = useState(false);

  // Proposal selective confirmation state (AC-14)
  const proposedCategories = useMemo(
    () => parseJsonArray<string>(item.pendingProposal?.categoriesJson),
    [item.pendingProposal?.categoriesJson]
  );
  const proposedSubtasks = useMemo(
    () => parseJsonArray<ProposedSubtask>(item.pendingProposal?.subtasksJson),
    [item.pendingProposal?.subtasksJson]
  );

  const [applySummary, setApplySummary] = useState(true);
  const [applyPriority, setApplyPriority] = useState(true);
  const [applyDueOn, setApplyDueOn] = useState(true);
  const [checkedCats, setCheckedCats] = useState<string[]>([]);
  const [checkedSubIdx, setCheckedSubIdx] = useState<number[]>([]);
  const [decidingProposal, setDecidingProposal] = useState(false);

  useEffect(() => {
    setTitle(item.title);
    setBody(item.body);
    setNewSubtask('');
  }, [item.id, item.title, item.body]);

  useEffect(() => {
    setApplySummary(true);
    setApplyPriority(true);
    setApplyDueOn(true);
    setCheckedCats(proposedCategories);
    setCheckedSubIdx(proposedSubtasks.map((_, idx) => idx));
  }, [item.pendingProposal?.id, proposedCategories, proposedSubtasks]);

  const handleDecideProposal = async (rejectAll: boolean) => {
    if (!item.pendingProposal) return;
    setDecidingProposal(true);
    try {
      const res = await api.decideProposal(item.pendingProposal.id, {
        rejectAll,
        applySummary,
        applyPriority,
        applyDueOn,
        confirmedCategoryNames: checkedCats,
        confirmedSubtaskIndexes: checkedSubIdx,
      });
      onUpdated(res.item);
      if (rejectAll) {
        onNotify('AI prijedlog odbijen.');
      } else {
        const subMsg = res.subtasksCreated > 0 ? ` (+${res.subtasksCreated} pod-zadataka)` : '';
        onNotify(`AI prijedlog primijenjen${subMsg}.`);
      }
    } catch (e) {
      onNotify(e instanceof Error ? e.message : 'Greška pri potvrdi prijedloga.');
    } finally {
      setDecidingProposal(false);
    }
  };

  const patch = async (payload: Parameters<typeof api.updateItem>[1]) => {
    setSaving(true);
    try {
      const updated = await api.updateItem(item.id, payload);
      onUpdated(updated);
    } catch (e) {
      onNotify(e instanceof Error ? e.message : 'Greška pri snimanju.');
    } finally {
      setSaving(false);
    }
  };

  const handleTitleBlur = () => {
    const trimmed = title.trim();
    if (trimmed && trimmed !== item.title) {
      void patch({ title: trimmed });
    } else {
      setTitle(item.title);
    }
  };

  const handleBodyBlur = () => {
    if (body !== item.body) {
      void patch({ body });
    }
  };

  const toggleCategory = (catId: string) => {
    const current = new Set(item.categories.map((c) => c.id));
    if (current.has(catId)) current.delete(catId);
    else current.add(catId);
    void patch({ categoryIds: Array.from(current) });
  };

  const handleAddSubtask = async (e: React.FormEvent) => {
    e.preventDefault();
    const t = newSubtask.trim();
    if (!t) return;
    try {
      await api.createItem({ title: t, parentId: item.id });
      setNewSubtask('');
      const refreshed = await api.getItem(item.id);
      onUpdated(refreshed);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Greška pri dodavanju pod-zadatka.');
    }
  };

  const toggleSubtask = async (subId: string, currentlyClosed: boolean) => {
    const closedStatus = statuses.find((s) => s.isClosed);
    const defaultStatus = statuses.find((s) => s.isDefault) ?? statuses[0];
    const nextStatusId = currentlyClosed ? defaultStatus?.id : closedStatus?.id;
    if (!nextStatusId) return;
    try {
      await api.updateItem(subId, { statusId: nextStatusId });
      const refreshed = await api.getItem(item.id);
      onUpdated(refreshed);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Greška pri ažuriranju pod-zadatka.');
    }
  };

  const handleRetryOcr = async (attId: string) => {
    try {
      await api.retryAttachmentOcr(attId);
      onNotify('OCR ponovo pokrenut u pozadini.');
      const refreshed = await api.getItem(item.id);
      onUpdated(refreshed);
    } catch (err) {
      onNotify(err instanceof Error ? err.message : 'Greška pri pokretanju OCR-a.');
    }
  };

  const handleDelete = async () => {
    await api.deleteItem(item.id);
    onDeleted(item.id);
  };

  const selectedCatIds = new Set(item.categories.map((c) => c.id));

  return (
    <aside className="detail-pane" aria-label="Detalj stavke">
      <div className="detail-header">
        <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
          <span
            className="nav-dot"
            style={{ background: item.statusColor, width: 10, height: 10 }}
          />
          <span style={{ fontSize: 12.5, color: 'var(--text-muted)', fontWeight: 500 }}>
            {item.sourceType === 'email'
              ? 'Mail'
              : item.sourceType === 'pdf'
                ? 'PDF dokument'
                : item.sourceType === 'ai'
                  ? 'AI unos'
                  : 'Bilješka / Zadatak'}
            {saving ? ' · Čuvanje…' : ''}
          </span>
        </div>
        <div style={{ display: 'flex', alignItems: 'center', gap: 4 }}>
          <button
            type="button"
            className="btn btn-ghost btn-sm"
            title="Obriši stavku"
            onClick={handleDelete}
          >
            <Trash2 size={15} />
          </button>
          <button
            type="button"
            className="btn btn-ghost btn-sm"
            title="Zatvori (Esc)"
            onClick={onClose}
          >
            <X size={16} />
          </button>
        </div>
      </div>

      <div className="detail-body">
        <input
          id="detail-title-input"
          className="detail-title-input"
          value={title}
          onChange={(e) => setTitle(e.target.value)}
          onBlur={handleTitleBlur}
          onKeyDown={(e) => {
            if (e.key === 'Enter') {
              e.currentTarget.blur();
            }
          }}
        />

        {/* Pending AI Proposal Card (per-field & per-subtask confirmation, AC-14) */}
        {item.pendingProposal && (
          <div className="proposal-card">
            <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: 8 }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: 6, fontWeight: 600, color: 'var(--accent)' }}>
                <Sparkles size={15} /> AI prijedlog ({item.pendingProposal.origin})
              </div>
              <span style={{ fontSize: 11.5, color: 'var(--text-muted)' }}>Označi šta prihvataš</span>
            </div>

            {item.pendingProposal.summary && (
              <label className="proposal-check-row">
                <input
                  type="checkbox"
                  checked={applySummary}
                  onChange={(e) => setApplySummary(e.target.checked)}
                />
                <span>
                  <strong>Sažetak:</strong> {item.pendingProposal.summary}
                </span>
              </label>
            )}

            {item.pendingProposal.priority !== null && (
              <label className="proposal-check-row">
                <input
                  type="checkbox"
                  checked={applyPriority}
                  onChange={(e) => setApplyPriority(e.target.checked)}
                />
                <span>
                  <strong>Prioritet:</strong>{' '}
                  {item.pendingProposal.priority === 1
                    ? '!1 Visok'
                    : item.pendingProposal.priority === 3
                      ? '!3 Nizak'
                      : '!2 Normalan'}
                </span>
              </label>
            )}

            {item.pendingProposal.dueOn && (
              <label className="proposal-check-row">
                <input
                  type="checkbox"
                  checked={applyDueOn}
                  onChange={(e) => setApplyDueOn(e.target.checked)}
                />
                <span>
                  <strong>Rok:</strong> {item.pendingProposal.dueOn}
                </span>
              </label>
            )}

            {proposedCategories.length > 0 && (
              <div style={{ marginTop: 6 }}>
                <div style={{ fontSize: 11.5, fontWeight: 600, color: 'var(--text-muted)', marginBottom: 4 }}>
                  Predložene kategorije:
                </div>
                <div style={{ display: 'flex', flexWrap: 'wrap', gap: 8 }}>
                  {proposedCategories.map((catName) => {
                    const checked = checkedCats.includes(catName);
                    return (
                      <label key={catName} className="proposal-chip-check">
                        <input
                          type="checkbox"
                          checked={checked}
                          onChange={(e) =>
                            setCheckedCats((prev) =>
                              e.target.checked ? [...prev, catName] : prev.filter((x) => x !== catName)
                            )
                          }
                        />
                        <span>#{catName}</span>
                      </label>
                    );
                  })}
                </div>
              </div>
            )}

            {proposedSubtasks.length > 0 && (
              <div style={{ marginTop: 8 }}>
                <div style={{ fontSize: 11.5, fontWeight: 600, color: 'var(--text-muted)', marginBottom: 4 }}>
                  Predloženi pod-zadaci ({checkedSubIdx.length}/{proposedSubtasks.length}):
                </div>
                {proposedSubtasks.map((sub, idx) => {
                  const checked = checkedSubIdx.includes(idx);
                  return (
                    <label key={idx} className="proposal-check-row">
                      <input
                        type="checkbox"
                        checked={checked}
                        onChange={(e) =>
                          setCheckedSubIdx((prev) =>
                            e.target.checked ? [...prev, idx] : prev.filter((x) => x !== idx)
                          )
                        }
                      />
                      <span>
                        {sub.title}
                        {sub.due_on ? ` (@${sub.due_on})` : ''}
                      </span>
                    </label>
                  );
                })}
              </div>
            )}

            <div style={{ display: 'flex', gap: 8, marginTop: 12 }}>
              <button
                type="button"
                className="btn btn-primary btn-sm"
                disabled={decidingProposal}
                onClick={() => void handleDecideProposal(false)}
              >
                <Check size={13} /> Potvrdi označeno
              </button>
              <button
                type="button"
                className="btn btn-sm"
                disabled={decidingProposal}
                onClick={() => void handleDecideProposal(true)}
              >
                Odbij
              </button>
            </div>
          </div>
        )}

        {/* Accepted AI Summary */}
        {item.aiSummary && (
          <div className="email-meta-card" style={{ borderLeft: '3px solid var(--accent)' }}>
            <div style={{ display: 'flex', alignItems: 'center', gap: 6, fontSize: 11.5, fontWeight: 600, color: 'var(--accent)' }}>
              <Sparkles size={13} /> AI sažetak
            </div>
            <div style={{ fontSize: 13 }}>{item.aiSummary}</div>
          </div>
        )}

        {item.sourceType === 'email' && (
          <div className="email-meta-card">
            <div style={{ display: 'flex', alignItems: 'center', gap: 6, fontWeight: 600 }}>
              <Mail size={14} />
              <span>
                {item.senderName ? `${item.senderName} ` : ''}
                {item.senderEmail ? `<${item.senderEmail}>` : 'Nepoznat pošiljalac'}
              </span>
            </div>
            {item.receivedAt && (
              <div style={{ color: 'var(--text-muted)', fontSize: 12 }}>
                Primljeno: {new Date(item.receivedAt).toLocaleString('bs-BA')}
              </div>
            )}
            {item.sourceUrl && (
              <a
                href={item.sourceUrl}
                target="_blank"
                rel="noreferrer"
                style={{
                  display: 'inline-flex',
                  alignItems: 'center',
                  gap: 5,
                  color: 'var(--accent)',
                  textDecoration: 'none',
                  fontWeight: 500,
                  marginTop: 2,
                }}
              >
                <ExternalLink size={13} /> Otvori original
              </a>
            )}
          </div>
        )}

        <div className="detail-grid">
          <div className="field-group">
            <label className="field-label" htmlFor="detail-status">Status</label>
            <select
              id="detail-status"
              className="select-control"
              value={item.statusId}
              onChange={(e) => void patch({ statusId: e.target.value })}
            >
              {statuses.map((s) => (
                <option key={s.id} value={s.id}>
                  {s.name}
                </option>
              ))}
            </select>
          </div>

          <div className="field-group">
            <label className="field-label" htmlFor="detail-priority">Prioritet</label>
            <select
              id="detail-priority"
              className="select-control"
              value={item.priority}
              onChange={(e) => void patch({ priority: Number(e.target.value) })}
            >
              <option value={1}>!1 Visok</option>
              <option value={2}>!2 Normalan</option>
              <option value={3}>!3 Nizak</option>
            </select>
          </div>

          <div className="field-group">
            <label className="field-label" htmlFor="detail-due-on">Rok (datum)</label>
            <input
              id="detail-due-on"
              type="date"
              className="input-control"
              value={item.dueOn ?? ''}
              onChange={(e) => {
                const v = e.target.value;
                void patch(v ? { dueOn: v } : { clearDueOn: true });
              }}
            />
          </div>

          <div className="field-group">
            <label className="field-label" htmlFor="detail-due-time">Vrijeme (opcionalno)</label>
            <input
              id="detail-due-time"
              type="time"
              className="input-control"
              value={item.dueTime ?? ''}
              disabled={!item.dueOn}
              onChange={(e) => {
                const v = e.target.value;
                void patch(v ? { dueTime: v } : { clearDueTime: true });
              }}
            />
          </div>
        </div>

        {/* Categories */}
        <div className="section-card">
          <div className="section-title">Kategorije</div>
          <div className="filter-pills">
            {categories.map((cat) => {
              const active = selectedCatIds.has(cat.id);
              return (
                <button
                  key={cat.id}
                  type="button"
                  className={`pill-btn ${active ? 'active' : ''}`}
                  onClick={() => toggleCategory(cat.id)}
                >
                  <span className="nav-dot" style={{ background: cat.color }} />
                  {cat.name}
                  {!cat.allowAi && <Lock size={11} aria-label="Bez AI pristupa" />}
                </button>
              );
            })}
          </div>
        </div>

        {/* AI visibility switch */}
        <div className="settings-row">
          <div style={{ display: 'flex', alignItems: 'center', gap: 8 }}>
            <Shield size={15} color={item.aiAccess === 'deny' ? '#dc2626' : '#0f766e'} />
            <div>
              <div style={{ fontSize: 13, fontWeight: 500 }}>
                Vidljivost za AI: {item.aiAccess === 'allow' ? 'Dozvoljeno' : 'Privatno (blokirano)'}
              </div>
              <div style={{ fontSize: 11.5, color: 'var(--text-muted)' }}>
                Razlog: {item.aiAccessWhy ?? 'default'}
              </div>
            </div>
          </div>
          <button
            type="button"
            className="btn btn-sm"
            onClick={() =>
              void patch({ aiAccess: item.aiAccess === 'allow' ? 'deny' : 'allow' })
            }
          >
            {item.aiAccess === 'allow' ? 'Sakrij od AI' : 'Dozvoli AI'}
          </button>
        </div>

        {/* Body */}
        <div className="section-card">
          <div className="section-title">Sadržaj / Bilješka</div>
          <textarea
            id="detail-body-input"
            className="textarea-control"
            placeholder="Dodaj bilješku ili detalje…"
            value={body}
            onChange={(e) => setBody(e.target.value)}
            onBlur={handleBodyBlur}
          />
        </div>

        {/* Attachments */}
        {item.attachments.length > 0 && (
          <div className="section-card">
            <div className="section-title">Prilozi ({item.attachments.length})</div>
            {item.attachments.map((att) => {
              const canPreview =
                att.mimeType === 'application/pdf' || att.mimeType.startsWith('image/');
              return (
                <div key={att.id} className="attachment-row">
                  <FileText size={16} color="var(--accent)" style={{ flexShrink: 0 }} />
                  <div className="att-info">
                    <div className="att-name" title={att.fileName}>
                      {att.fileName}
                    </div>
                    <div className="att-sub">
                      <span>{formatBytes(att.sizeBytes)}</span>
                      {att.textState !== 'none' && (
                        <span className={`ocr-badge ocr-${att.textState}`}>
                          {att.textState === 'text' && 'Tekst pretraživ'}
                          {att.textState === 'ocr' && 'OCR pretraživ'}
                          {att.textState === 'pending' && 'Izvlačenje teksta…'}
                          {att.textState === 'failed' && 'OCR neuspio'}
                        </span>
                      )}
                    </div>
                  </div>
                  <div style={{ display: 'flex', gap: 4 }}>
                    {att.textState === 'failed' && (
                      <button
                        type="button"
                        className="btn btn-sm"
                        title="Pokušaj OCR ponovo"
                        onClick={() => void handleRetryOcr(att.id)}
                      >
                        <RefreshCw size={13} />
                      </button>
                    )}
                    {canPreview && (
                      <a
                        className="btn btn-sm"
                        href={api.attachmentContentUrl(att.id, false)}
                        target="_blank"
                        rel="noreferrer"
                        title="Otvori u novom tabu"
                      >
                        <Eye size={13} />
                      </a>
                    )}
                    <a
                      className="btn btn-sm"
                      href={api.attachmentContentUrl(att.id, true)}
                      title="Preuzmi"
                    >
                      <Download size={13} />
                    </a>
                  </div>
                </div>
              );
            })}
          </div>
        )}

        {/* Subtasks */}
        <div className="section-card">
          <div className="section-title">
            <span>Pod-zadaci ({item.subtasks.length})</span>
          </div>
          {item.subtasks.map((sub) => (
            <div key={sub.id} className="subtask-row">
              <button
                type="button"
                className={`check-btn ${sub.isClosed ? 'checked' : ''}`}
                onClick={() => void toggleSubtask(sub.id, sub.isClosed)}
                aria-label="Označi pod-zadatak"
              >
                <Check size={12} strokeWidth={3} />
              </button>
              <span
                style={{
                  flex: 1,
                  fontSize: 13.5,
                  textDecoration: sub.isClosed ? 'line-through' : 'none',
                  color: sub.isClosed ? 'var(--text-muted)' : 'var(--text-primary)',
                }}
              >
                {sub.title}
              </span>
            </div>
          ))}

          <form onSubmit={handleAddSubtask} className="inline-form">
            <input
              type="text"
              className="input-control"
              style={{ flex: 1 }}
              placeholder="Dodaj pod-zadatak…"
              value={newSubtask}
              onChange={(e) => setNewSubtask(e.target.value)}
            />
            <button type="submit" className="btn btn-sm">
              <Plus size={14} /> Dodaj
            </button>
          </form>
        </div>
      </div>
    </aside>
  );
}
