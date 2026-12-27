import Dexie, { type Table } from 'dexie';

export interface OfflineSyncMeta {
  id: 'local';
  deviceId: string;
  lastPullSeq: number;
  lastSyncAt: string | null;
}

export interface OfflineStatusRow {
  id: string;
  name: string;
  color: string;
  isDefault: boolean;
  isClosed: boolean;
  sortOrder: number;
  updatedAt: string;
  updatedBy: string;
  isDeleted: boolean;
  serverSeq: number | null;
  dirty: number;
}

export interface OfflineCategoryRow {
  id: string;
  name: string;
  color: string;
  allowAi: boolean;
  parentId: string | null;
  sortOrder: number;
  updatedAt: string;
  updatedBy: string;
  isDeleted: boolean;
  serverSeq: number | null;
  dirty: number;
}

export interface OfflineItemRow {
  id: string;
  parentId: string | null;
  title: string;
  body: string;
  sourceType: 'manual' | 'email' | 'pdf' | 'ai';
  sourceApp: string | null;
  sourceRef: string | null;
  sourceUrl: string | null;
  senderName: string | null;
  senderEmail: string | null;
  receivedAt: string | null;
  statusId: string;
  priority: number;
  dueOn: string | null;
  dueTime: string | null;
  aiAccess: 'allow' | 'deny';
  aiAccessWhy: string | null;
  aiSummary: string | null;
  createdAt: string;
  updatedAt: string;
  updatedBy: string;
  isDeleted: boolean;
  serverSeq: number | null;
  dirty: number;
}

export interface OfflineItemCategoryRow {
  key: string; // `${itemId}|${categoryId}`
  itemId: string;
  categoryId: string;
  updatedAt: string;
  updatedBy: string;
  isDeleted: boolean;
  serverSeq: number | null;
  dirty: number;
}

export interface OfflineVaultMetaRow {
  id: 'vault';
  kdf: string;
  kdfParamsJson: string;
  salt: string;
  wrappedVkPassword: string;
  wrappedVkRecovery: string;
  keyVersion: number;
  createdAt: string;
  updatedAt: string;
  updatedBy: string;
  isDeleted: boolean;
  serverSeq: number | null;
  dirty: number;
}

export interface OfflineVaultItemRow {
  id: string;
  payloadEncrypted: string;
  nonce: string;
  keyVersion: number;
  createdAt: string;
  updatedAt: string;
  updatedBy: string;
  isDeleted: boolean;
  serverSeq: number | null;
  dirty: number;
}

class SidroOfflineDb extends Dexie {
  syncState!: Table<OfflineSyncMeta, string>;
  statuses!: Table<OfflineStatusRow, string>;
  categories!: Table<OfflineCategoryRow, string>;
  items!: Table<OfflineItemRow, string>;
  itemCategories!: Table<OfflineItemCategoryRow, string>;
  vaultMeta!: Table<OfflineVaultMetaRow, string>;
  vaultItems!: Table<OfflineVaultItemRow, string>;

  constructor() {
    super('SidroOfflineV3');
    this.version(1).stores({
      syncState: 'id',
      statuses: 'id, dirty, serverSeq',
      categories: 'id, dirty, serverSeq',
      items: 'id, statusId, parentId, dueOn, dirty, serverSeq',
      itemCategories: 'key, itemId, categoryId, dirty, serverSeq',
      vaultMeta: 'id, dirty, serverSeq',
      vaultItems: 'id, dirty, serverSeq',
    });
  }
}

export const offlineDb = new SidroOfflineDb();

export function foldOfflineText(input: string): string {
  return (input || '')
    .toLowerCase()
    .replace(/đ/g, 'd')
    .normalize('NFD')
    .replace(/[\u0300-\u036f]/g, '')
    .trim();
}

export async function ensureOfflineDeviceId(): Promise<OfflineSyncMeta> {
  const existing = await offlineDb.syncState.get('local');
  if (existing) return existing;
  const created: OfflineSyncMeta = {
    id: 'local',
    deviceId: 'pwa-' + crypto.randomUUID(),
    lastPullSeq: 0,
    lastSyncAt: null,
  };
  await offlineDb.syncState.put(created);
  return created;
}

export async function createOfflineCapture(input: {
  title: string;
  body?: string;
  statusId: string;
  priority: number;
  dueOn: string | null;
  dueTime: string | null;
  isPrivate: boolean;
  categoryIds: string[];
}): Promise<OfflineItemRow> {
  const meta = await ensureOfflineDeviceId();
  const now = new Date().toISOString();
  const id = crypto.randomUUID();
  const row: OfflineItemRow = {
    id,
    parentId: null,
    title: input.title,
    body: input.body ?? '',
    sourceType: 'manual',
    sourceApp: 'pwa-offline',
    sourceRef: null,
    sourceUrl: null,
    senderName: null,
    senderEmail: null,
    receivedAt: null,
    statusId: input.statusId,
    priority: input.priority,
    dueOn: input.dueOn,
    dueTime: input.dueTime,
    aiAccess: input.isPrivate ? 'deny' : 'allow',
    aiAccessWhy: input.isPrivate ? 'token_p' : 'default',
    aiSummary: null,
    createdAt: now,
    updatedAt: now,
    updatedBy: meta.deviceId,
    isDeleted: false,
    serverSeq: null,
    dirty: 1,
  };

  await offlineDb.transaction('rw', offlineDb.items, offlineDb.itemCategories, async () => {
    await offlineDb.items.put(row);
    for (const catId of input.categoryIds) {
      await offlineDb.itemCategories.put({
        key: `${id}|${catId}`,
        itemId: id,
        categoryId: catId,
        updatedAt: now,
        updatedBy: meta.deviceId,
        isDeleted: false,
        serverSeq: null,
        dirty: 1,
      });
    }
  });
  return row;
}

export async function countPendingOfflineChanges(): Promise<number> {
  const [a, b, c] = await Promise.all([
    offlineDb.items.where('dirty').equals(1).count(),
    offlineDb.itemCategories.where('dirty').equals(1).count(),
    offlineDb.vaultItems.where('dirty').equals(1).count(),
  ]);
  return a + b + c;
}

export async function searchOfflineItems(query: string): Promise<OfflineItemRow[]> {
  const all = await offlineDb.items.filter((i) => !i.isDeleted && !i.parentId).toArray();
  const needle = foldOfflineText(query);
  if (!needle) return all.sort((a, b) => b.createdAt.localeCompare(a.createdAt));

  const terms = needle.split(/\s+/).filter(Boolean);
  return all
    .filter((i) => {
      const hay = foldOfflineText(`${i.title} ${i.senderName ?? ''} ${i.senderEmail ?? ''} ${i.body}`);
      return terms.every((t) => hay.includes(t));
    })
    .sort((a, b) => b.createdAt.localeCompare(a.createdAt));
}

interface SyncEnvelope {
  table: string;
  rowId: string;
  baseSeq: number | null;
  serverSeq: number | null;
  updatedAt: string;
  updatedBy: string;
  isDeleted: boolean;
  data: Record<string, unknown>;
}

/**
 * Push-first -> Pull sync protocol in TypeScript over Dexie IndexedDB (Phase 8 PWA).
 */
export async function syncPwaWithServer(bearerToken: string | null): Promise<{ pushed: number; pulled: number }> {
  const meta = await ensureOfflineDeviceId();
  const headers: Record<string, string> = {
    'Content-Type': 'application/json',
    'X-Sidro-Client': 'pwa',
  };
  if (bearerToken) headers['Authorization'] = `Bearer ${bearerToken}`;

  let pushed = 0;
  let pulled = 0;

  // 1. Collect dirty rows and Push
  const dirtyItems = await offlineDb.items.where('dirty').equals(1).toArray();
  const dirtyLinks = await offlineDb.itemCategories.where('dirty').equals(1).toArray();
  const dirtyVaultMeta = await offlineDb.vaultMeta.where('dirty').equals(1).toArray();
  const dirtyVaultItems = await offlineDb.vaultItems.where('dirty').equals(1).toArray();

  const envelopes: SyncEnvelope[] = [
    ...dirtyItems.map((r) => ({
      table: 'items',
      rowId: r.id,
      baseSeq: r.serverSeq,
      serverSeq: null,
      updatedAt: r.updatedAt,
      updatedBy: r.updatedBy,
      isDeleted: r.isDeleted,
      data: { ...r } as Record<string, unknown>,
    })),
    ...dirtyLinks.map((r) => ({
      table: 'item_categories',
      rowId: r.key,
      baseSeq: r.serverSeq,
      serverSeq: null,
      updatedAt: r.updatedAt,
      updatedBy: r.updatedBy,
      isDeleted: r.isDeleted,
      data: { ...r } as Record<string, unknown>,
    })),
    ...dirtyVaultMeta.map((r) => ({
      table: 'vault_meta',
      rowId: 'vault',
      baseSeq: r.serverSeq,
      serverSeq: null,
      updatedAt: r.updatedAt,
      updatedBy: r.updatedBy,
      isDeleted: r.isDeleted,
      data: { ...r } as Record<string, unknown>,
    })),
    ...dirtyVaultItems.map((r) => ({
      table: 'vault_items',
      rowId: r.id,
      baseSeq: r.serverSeq,
      serverSeq: null,
      updatedAt: r.updatedAt,
      updatedBy: r.updatedBy,
      isDeleted: r.isDeleted,
      data: { ...r } as Record<string, unknown>,
    })),
  ];

  if (envelopes.length > 0) {
    const pushRes = await fetch('/api/sync/push', {
      method: 'POST',
      headers,
      credentials: 'include',
      body: JSON.stringify({ schemaVersion: 1, deviceId: meta.deviceId, rows: envelopes }),
    });
    if (!pushRes.ok) throw new Error(`Sync push greška (${pushRes.status})`);
    const pushJson = (await pushRes.json()) as {
      results: Array<{ table: string; rowId: string; status: string; serverSeq: number | null }>;
    };

    for (const ack of pushJson.results) {
      if (ack.table === 'items') {
        await offlineDb.items.update(ack.rowId, {
          dirty: 0,
          ...(ack.status === 'accepted' ? { serverSeq: ack.serverSeq } : {}),
        });
      } else if (ack.table === 'item_categories') {
        await offlineDb.itemCategories.update(ack.rowId, {
          dirty: 0,
          ...(ack.status === 'accepted' ? { serverSeq: ack.serverSeq } : {}),
        });
      } else if (ack.table === 'vault_meta') {
        await offlineDb.vaultMeta.update('vault', {
          dirty: 0,
          ...(ack.status === 'accepted' ? { serverSeq: ack.serverSeq } : {}),
        });
      } else if (ack.table === 'vault_items') {
        await offlineDb.vaultItems.update(ack.rowId, {
          dirty: 0,
          ...(ack.status === 'accepted' ? { serverSeq: ack.serverSeq } : {}),
        });
      }
      pushed++;
    }
  }

  // 2. Pull incremental rows from server
  let since = meta.lastPullSeq;
  let hasMore = true;
  while (hasMore) {
    const pullRes = await fetch(`/api/sync/pull?since=${since}&limit=500&schemaVersion=1`, {
      headers,
      credentials: 'include',
    });
    if (!pullRes.ok) throw new Error(`Sync pull greška (${pullRes.status})`);
    const pullJson = (await pullRes.json()) as {
      nextSince: number;
      hasMore: boolean;
      rows: SyncEnvelope[];
    };

    await offlineDb.transaction(
      'rw',
      [
        offlineDb.statuses,
        offlineDb.categories,
        offlineDb.items,
        offlineDb.itemCategories,
        offlineDb.vaultMeta,
        offlineDb.vaultItems,
        offlineDb.syncState,
      ],
      async () => {
        for (const env of pullJson.rows) {
          const d = env.data;
          if (env.table === 'statuses') {
            const cur = await offlineDb.statuses.get(env.rowId);
            if (!cur || cur.dirty === 0) {
              await offlineDb.statuses.put({ ...(d as unknown as OfflineStatusRow), serverSeq: env.serverSeq, dirty: 0 });
            }
          } else if (env.table === 'categories') {
            const cur = await offlineDb.categories.get(env.rowId);
            if (!cur || cur.dirty === 0) {
              await offlineDb.categories.put({ ...(d as unknown as OfflineCategoryRow), serverSeq: env.serverSeq, dirty: 0 });
            }
          } else if (env.table === 'items') {
            const cur = await offlineDb.items.get(env.rowId);
            if (!cur || cur.dirty === 0) {
              await offlineDb.items.put({ ...(d as unknown as OfflineItemRow), serverSeq: env.serverSeq, dirty: 0 });
            }
          } else if (env.table === 'item_categories') {
            const cur = await offlineDb.itemCategories.get(env.rowId);
            if (!cur || cur.dirty === 0) {
              await offlineDb.itemCategories.put({
                ...(d as unknown as OfflineItemCategoryRow),
                key: env.rowId,
                serverSeq: env.serverSeq,
                dirty: 0,
              });
            }
          } else if (env.table === 'vault_meta') {
            const cur = await offlineDb.vaultMeta.get('vault');
            if (!cur || cur.dirty === 0) {
              await offlineDb.vaultMeta.put({ ...(d as unknown as OfflineVaultMetaRow), id: 'vault', serverSeq: env.serverSeq, dirty: 0 });
            }
          } else if (env.table === 'vault_items') {
            const cur = await offlineDb.vaultItems.get(env.rowId);
            if (!cur || cur.dirty === 0) {
              await offlineDb.vaultItems.put({ ...(d as unknown as OfflineVaultItemRow), serverSeq: env.serverSeq, dirty: 0 });
            }
          }
          pulled++;
        }

        since = Math.max(since, pullJson.nextSince);
        await offlineDb.syncState.update('local', {
          lastPullSeq: since,
          lastSyncAt: new Date().toISOString(),
        });
      }
    );

    hasMore = pullJson.hasMore;
  }

  return { pushed, pulled };
}
