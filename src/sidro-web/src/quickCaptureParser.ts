import type { Category } from './types';

export interface ParsedQuickCapture {
  title: string;
  categories: Category[];
  dueOn: string | null;
  dueTime: string | null;
  priority: number;
  isPrivate: boolean;
  openVault: boolean;
}

const ISO_DATE_RE = /^\d{4}-\d{2}-\d{2}$/;
const TIME_RE = /^([01]?\d|2[0-3]):([0-5]\d)$/;

const DAY_MAP: Record<string, number> = {
  ned: 0, nedjelja: 0, nedelja: 0, sun: 0, sunday: 0,
  pon: 1, ponedjeljak: 1, ponedeljak: 1, mon: 1, monday: 1,
  uto: 2, utorak: 2, tue: 2, tuesday: 2,
  sri: 3, srijeda: 3, sreda: 3, wed: 3, wednesday: 3,
  cet: 4, cetvrtak: 4, thu: 4, thursday: 4,
  pet: 5, petak: 5, fri: 5, friday: 5,
  sub: 6, subota: 6, sat: 6, saturday: 6,
};

export function foldFull(input: string): string {
  return input
    .toLowerCase()
    .replace(/đ/g, 'd')
    .normalize('NFD')
    .replace(/[\u0300-\u036f]/g, '')
    .normalize('NFC');
}

function formatLocalDate(d: Date): string {
  const y = d.getFullYear();
  const m = String(d.getMonth() + 1).padStart(2, '0');
  const day = String(d.getDate()).padStart(2, '0');
  return `${y}-${m}-${day}`;
}

function addDays(base: Date, days: number): Date {
  const d = new Date(base.getFullYear(), base.getMonth(), base.getDate() + days);
  return d;
}

function resolveDateToken(folded: string, today: Date): string | null {
  if (folded === 'danas' || folded === 'today') return formatLocalDate(today);
  if (folded === 'sutra' || folded === 'tomorrow') return formatLocalDate(addDays(today, 1));
  if (folded === 'prekosutra') return formatLocalDate(addDays(today, 2));

  if (folded in DAY_MAP) {
    const targetDay = DAY_MAP[folded];
    let diff = (targetDay - today.getDay() + 7) % 7;
    if (diff === 0) diff = 7;
    return formatLocalDate(addDays(today, diff));
  }

  if (ISO_DATE_RE.test(folded)) {
    return folded;
  }

  return null;
}

export function parseQuickCapture(rawInput: string, knownCategories: Category[], todayOverride?: Date): ParsedQuickCapture {
  const today = todayOverride ?? new Date();
  const trimmed = rawInput.trim();
  if (!trimmed) {
    return { title: '', categories: [], dueOn: null, dueTime: null, priority: 2, isPrivate: false, openVault: false };
  }

  const catMap = new Map<string, Category>();
  for (const cat of knownCategories) {
    catMap.set(foldFull(cat.name).replace(/\s+/g, ''), cat);
    catMap.set(foldFull(cat.name), cat);
  }

  const parts = trimmed.split(/\s+/);
  const titleParts: string[] = [];
  const matchedCats: Category[] = [];
  const seenCats = new Set<string>();

  let dueOn: string | null = null;
  let dueTime: string | null = null;
  let priority = 2;
  let isPrivate = false;
  let openVault = false;

  for (let i = 0; i < parts.length; i++) {
    const token = parts[i];
    const folded = foldFull(token);

    if (folded === '!sef') {
      openVault = true;
      continue;
    }
    if (folded === '!p') {
      isPrivate = true;
      continue;
    }
    if (folded === '!1' || folded === '!2' || folded === '!3') {
      priority = Number(folded[1]);
      continue;
    }
    if (token.startsWith('#') && token.length > 1) {
      const found = catMap.get(foldFull(token.slice(1)));
      if (found) {
        if (!seenCats.has(found.id)) {
          seenCats.add(found.id);
          matchedCats.push(found);
        }
        continue;
      }
      titleParts.push(token);
      continue;
    }
    if (token.startsWith('@') && token.length > 1) {
      const resolved = resolveDateToken(foldFull(token.slice(1)), today);
      if (resolved) {
        dueOn = resolved;
        if (i + 1 < parts.length) {
          const tm = TIME_RE.exec(parts[i + 1]);
          if (tm) {
            dueTime = `${tm[1].padStart(2, '0')}:${tm[2]}`;
            i++;
          }
        }
        continue;
      }
      titleParts.push(token);
      continue;
    }

    titleParts.push(token);
  }

  return {
    title: openVault ? '' : titleParts.join(' ').trim(),
    categories: matchedCats,
    dueOn,
    dueTime,
    priority,
    isPrivate,
    openVault,
  };
}
