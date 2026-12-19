export interface Category {
  id: string;
  name: string;
  color: string;
  allowAi: boolean;
  parentId: string | null;
  sortOrder: number;
}

export interface Status {
  id: string;
  name: string;
  color: string;
  isDefault: boolean;
  isClosed: boolean;
  sortOrder: number;
}

export interface Attachment {
  id: string;
  itemId: string;
  fileName: string;
  mimeType: string;
  sizeBytes: number;
  sha256: string;
  textState: 'none' | 'pending' | 'text' | 'ocr' | 'failed';
  hasExtractedText: boolean;
  createdAt: string;
}

export interface Subtask {
  id: string;
  title: string;
  statusId: string;
  isClosed: boolean;
  dueOn: string | null;
  dueTime: string | null;
  priority: number;
}

export interface AiProposal {
  id: string;
  itemId: string;
  origin: string;
  summary: string | null;
  categoriesJson: string;
  priority: number | null;
  dueOn: string | null;
  subtasksJson: string;
  state: string;
  decidedAt: string | null;
  createdAt: string;
}

export interface ItemListEntry {
  id: string;
  parentId: string | null;
  title: string;
  bodyPreview: string | null;
  snippet: string | null;
  sourceType: 'manual' | 'email' | 'pdf' | 'ai';
  sourceApp: string | null;
  senderName: string | null;
  senderEmail: string | null;
  receivedAt: string | null;
  statusId: string;
  statusName: string;
  statusColor: string;
  isClosed: boolean;
  priority: number;
  dueOn: string | null;
  dueTime: string | null;
  aiAccess: 'allow' | 'deny';
  aiAccessWhy: string | null;
  aiSummary: string | null;
  attachmentCount: number;
  subtaskCount: number;
  completedSubtaskCount: number;
  hasPendingProposal: boolean;
  categories: Category[];
  createdAt: string;
  updatedAt: string;
}

export interface ItemDetail {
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
  statusName: string;
  statusColor: string;
  isClosed: boolean;
  priority: number;
  dueOn: string | null;
  dueTime: string | null;
  aiAccess: 'allow' | 'deny';
  aiAccessWhy: string | null;
  aiSummary: string | null;
  categories: Category[];
  attachments: Attachment[];
  subtasks: Subtask[];
  pendingProposal: AiProposal | null;
  createdAt: string;
  updatedAt: string;
  isDeleted: boolean;
}

export interface PagedResult<T> {
  items: T[];
  nextCursor: string | null;
  totalCount: number;
}

export interface PrivacyRule {
  id: string;
  matchType: 'sender_email' | 'sender_domain' | 'subject_contains';
  pattern: string;
  aiAccess: 'allow' | 'deny';
}

export interface SystemStatus {
  mode: string;
  openItems: number;
  pendingOcr: number;
  failedOcr: number;
  failedIngests: number;
  watchedFolder: string;
  watchedFolderEnabled: boolean;
}

export interface FailedIngest {
  id: string;
  fileName: string;
  sourceApp: string;
  reason: string;
  createdAt: string;
}

export interface FailedOcrEntry {
  attachmentId: string;
  itemId: string;
  itemTitle: string;
  fileName: string;
  reason: string;
  createdAt: string;
}

export interface FailedIngestsResponse {
  failedIngests: FailedIngest[];
  failedOcr: FailedOcrEntry[];
}

export interface IngestFileResponse {
  item: ItemDetail;
  duplicate: boolean;
  restored: boolean;
  attachmentsAdded: number;
}
