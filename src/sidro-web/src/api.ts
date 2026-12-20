import type {
  AiConnection,
  AuditLogEntry,
  Category,
  CreatedAiConnectionResponse,
  DecideProposalRequest,
  FailedIngestsResponse,
  IngestFileResponse,
  ItemDetail,
  ItemListEntry,
  PagedResult,
  PrivacyRule,
  Status,
  SystemStatus,
} from './types';

let bearerToken: string | null = null;

export function setBearerToken(token: string | null) {
  bearerToken = token ? token.trim() : null;
}

export class ApiError extends Error {
  status: number;
  code: string;

  constructor(status: number, code: string, message: string) {
    super(message);
    this.status = status;
    this.code = code;
  }
}

async function request<T>(path: string, init: RequestInit = {}): Promise<T> {
  const headers = new Headers(init.headers ?? {});
  headers.set('X-Sidro-Client', 'web');
  if (bearerToken) {
    headers.set('Authorization', `Bearer ${bearerToken}`);
  }
  if (init.body && !(init.body instanceof FormData) && !headers.has('Content-Type')) {
    headers.set('Content-Type', 'application/json');
  }

  const res = await fetch(path, {
    ...init,
    headers,
    credentials: 'include',
  });

  if (res.status === 204) {
    return undefined as T;
  }

  const text = await res.text();
  let parsed: unknown = null;
  try {
    parsed = text ? JSON.parse(text) : null;
  } catch {
    parsed = null;
  }

  if (!res.ok) {
    const errObj = parsed as { code?: string; message?: string } | null;
    throw new ApiError(
      res.status,
      errObj?.code ?? 'http_error',
      errObj?.message ?? `Greška servera (${res.status}).`
    );
  }

  return parsed as T;
}

export const api = {
  exchangeCode: (code: string) =>
    request<{ authenticated: boolean; actor: string }>('/api/auth/exchange', {
      method: 'POST',
      body: JSON.stringify({ code }),
    }),

  me: () => request<{ authenticated: boolean; actor: string; mode: string; version: string }>('/api/auth/me'),

  status: () => request<SystemStatus>('/api/status'),

  rotateExtensionKey: () =>
    request<{ key: string }>('/api/auth/extension-key', { method: 'POST' }),

  listItems: (params: Record<string, string | number | boolean | undefined | null>) => {
    const qs = new URLSearchParams();
    for (const [k, v] of Object.entries(params)) {
      if (v !== undefined && v !== null && v !== '') {
        qs.set(k, String(v));
      }
    }
    const query = qs.toString();
    return request<PagedResult<ItemListEntry>>(`/api/items${query ? `?${query}` : ''}`);
  },

  createItem: (payload: {
    rawLine?: string;
    title?: string;
    body?: string;
    parentId?: string;
    statusId?: string;
    priority?: number;
    dueOn?: string | null;
    dueTime?: string | null;
    categoryIds?: string[];
    private?: boolean;
  }) =>
    request<ItemDetail | { openVault: true }>('/api/items', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),

  getItem: (id: string) => request<ItemDetail>(`/api/items/${encodeURIComponent(id)}`),

  updateItem: (
    id: string,
    payload: {
      title?: string;
      body?: string;
      statusId?: string;
      priority?: number;
      dueOn?: string | null;
      clearDueOn?: boolean;
      dueTime?: string | null;
      clearDueTime?: boolean;
      aiAccess?: 'allow' | 'deny';
      categoryIds?: string[];
    }
  ) =>
    request<ItemDetail>(`/api/items/${encodeURIComponent(id)}`, {
      method: 'PATCH',
      body: JSON.stringify(payload),
    }),

  deleteItem: (id: string) =>
    request<void>(`/api/items/${encodeURIComponent(id)}`, { method: 'DELETE' }),

  restoreItem: (id: string) =>
    request<ItemDetail>(`/api/items/${encodeURIComponent(id)}/restore`, { method: 'POST' }),

  ingestFile: (file: File, isPrivate: boolean) => {
    const fd = new FormData();
    fd.append('file', file, file.name);
    fd.append('private', isPrivate ? 'true' : 'false');
    fd.append('sourceApp', 'web');
    return request<IngestFileResponse>('/api/ingest/file', {
      method: 'POST',
      body: fd,
    });
  },

  attachmentContentUrl: (id: string, download = false) =>
    `/api/attachments/${encodeURIComponent(id)}/content${download ? '?download=true' : ''}`,

  retryAttachmentOcr: (id: string) =>
    request<{ queued: boolean }>(`/api/attachments/${encodeURIComponent(id)}/retry-ocr`, {
      method: 'POST',
    }),

  listCategories: () => request<Category[]>('/api/categories'),
  createCategory: (payload: { name: string; color: string; allowAi: boolean }) =>
    request<Category>('/api/categories', { method: 'POST', body: JSON.stringify(payload) }),
  updateCategory: (id: string, payload: Partial<Category>) =>
    request<Category>(`/api/categories/${encodeURIComponent(id)}`, {
      method: 'PATCH',
      body: JSON.stringify(payload),
    }),
  deleteCategory: (id: string) =>
    request<void>(`/api/categories/${encodeURIComponent(id)}`, { method: 'DELETE' }),

  listStatuses: () => request<Status[]>('/api/statuses'),
  createStatus: (payload: { name: string; color: string; isDefault: boolean; isClosed: boolean; sortOrder: number }) =>
    request<Status>('/api/statuses', { method: 'POST', body: JSON.stringify(payload) }),
  updateStatus: (id: string, payload: Partial<Status>) =>
    request<Status>(`/api/statuses/${encodeURIComponent(id)}`, {
      method: 'PATCH',
      body: JSON.stringify(payload),
    }),
  deleteStatus: (id: string) =>
    request<void>(`/api/statuses/${encodeURIComponent(id)}`, { method: 'DELETE' }),

  listPrivacyRules: () => request<PrivacyRule[]>('/api/privacy-rules'),
  createPrivacyRule: (payload: { matchType: PrivacyRule['matchType']; pattern: string; aiAccess: 'allow' | 'deny' }) =>
    request<PrivacyRule>('/api/privacy-rules', { method: 'POST', body: JSON.stringify(payload) }),
  deletePrivacyRule: (id: string) =>
    request<void>(`/api/privacy-rules/${encodeURIComponent(id)}`, { method: 'DELETE' }),

  getSettings: () => request<Record<string, string>>('/api/settings'),
  saveSettings: (updates: Record<string, string>) =>
    request<Record<string, string>>('/api/settings', {
      method: 'PUT',
      body: JSON.stringify(updates),
    }),

  getFailedIngests: () => request<FailedIngestsResponse>('/api/failed-ingests'),
  retryFailedIngest: (id: string) =>
    request<{ retried: boolean; item: ItemDetail }>(`/api/failed-ingests/${encodeURIComponent(id)}/retry`, {
      method: 'POST',
    }),
  dismissFailedIngest: (id: string) =>
    request<void>(`/api/failed-ingests/${encodeURIComponent(id)}`, { method: 'DELETE' }),

  decideProposal: (proposalId: string, payload: DecideProposalRequest) =>
    request<{ subtasksCreated: number; item: ItemDetail }>(`/api/proposals/${encodeURIComponent(proposalId)}/decide`, {
      method: 'POST',
      body: JSON.stringify(payload),
    }),

  listAiConnections: () => request<AiConnection[]>('/api/ai-connections'),
  createAiConnection: (payload: { name: string; allowWrite: boolean }) =>
    request<CreatedAiConnectionResponse>('/api/ai-connections', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  updateAiConnection: (id: string, allowWrite: boolean) =>
    request<AiConnection>(`/api/ai-connections/${encodeURIComponent(id)}`, {
      method: 'PATCH',
      body: JSON.stringify({ allowWrite }),
    }),
  revokeAiConnection: (id: string) =>
    request<void>(`/api/ai-connections/${encodeURIComponent(id)}`, { method: 'DELETE' }),

  getAuditLog: (limit = 40) => request<AuditLogEntry[]>(`/api/audit-log?limit=${limit}`),
};
