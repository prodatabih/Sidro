const SHARE_DB_NAME = 'SidroShareQueueV1';
const SHARE_STORE_NAME = 'shares';

export interface QueuedShareFile {
  name: string;
  type: string;
  blob: Blob;
}

export interface PendingShareRecord {
  id: string;
  title: string;
  text: string;
  url: string;
  files: QueuedShareFile[];
  createdAt: string;
}

function openShareDb(): Promise<IDBDatabase> {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(SHARE_DB_NAME, 1);
    req.onupgradeneeded = () => {
      const db = req.result;
      if (!db.objectStoreNames.contains(SHARE_STORE_NAME)) {
        db.createObjectStore(SHARE_STORE_NAME, { keyPath: 'id' });
      }
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

/**
 * Reads and removes all queued Android Web Share Target payloads from IndexedDB
 * (ordered oldest-first, or with preferredId first if present).
 */
export async function takePendingShares(preferredId?: string | null): Promise<PendingShareRecord[]> {
  if (typeof indexedDB === 'undefined') return [];
  let db: IDBDatabase;
  try {
    db = await openShareDb();
  } catch {
    return [];
  }

  return new Promise((resolve, reject) => {
    const tx = db.transaction(SHARE_STORE_NAME, 'readwrite');
    const store = tx.objectStore(SHARE_STORE_NAME);
    const getAllReq = store.getAll();

    getAllReq.onsuccess = () => {
      const rows = (getAllReq.result as PendingShareRecord[]) ?? [];
      for (const r of rows) {
        store.delete(r.id);
      }
      rows.sort((a, b) => {
        if (preferredId && a.id === preferredId) return -1;
        if (preferredId && b.id === preferredId) return 1;
        return a.createdAt.localeCompare(b.createdAt);
      });
      tx.oncomplete = () => {
        db.close();
        resolve(rows);
      };
    };

    getAllReq.onerror = () => {
      db.close();
      reject(getAllReq.error);
    };
    tx.onerror = () => {
      db.close();
      reject(tx.error);
    };
  });
}
