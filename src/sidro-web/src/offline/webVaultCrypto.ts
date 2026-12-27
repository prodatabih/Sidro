import { argon2id } from 'hash-wasm';

export const WRAP_VK_PASSWORD_AAD = 'sidro:vault:vk:password';
export const WRAP_VK_RECOVERY_AAD = 'sidro:vault:vk:recovery';

export interface WebVaultPayload {
  title: string;
  kind: 'password' | 'card' | 'pin' | 'note';
  username: string;
  secret: string;
  pin: string;
  url: string;
  notes: string;
}

export interface WebVaultKdfParams {
  m: number; // KiB (65536 = 64 MiB)
  t: number; // iterations (3)
  p: number; // parallelism (1)
}

function bytesToBase64(bytes: Uint8Array): string {
  let binary = '';
  for (let i = 0; i < bytes.length; i++) binary += String.fromCharCode(bytes[i]);
  return btoa(binary);
}

function base64ToBytes(b64: string): Uint8Array {
  const binary = atob(b64);
  const out = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) out[i] = binary.charCodeAt(i);
  return out;
}

function toArrayBuffer(bytes: Uint8Array): ArrayBuffer {
  const copy = new Uint8Array(bytes.byteLength);
  copy.set(bytes);
  return copy.buffer;
}

function utf8Bytes(str: string): Uint8Array {
  return new TextEncoder().encode(str);
}

/**
 * Encodes a JS string as UTF-16LE bytes (exact match to .NET NSec's string overload)
 * so existing desktop vaults unlock seamlessly in the browser.
 */
export function utf16leBytes(str: string): Uint8Array {
  const out = new Uint8Array(str.length * 2);
  for (let i = 0; i < str.length; i++) {
    const code = str.charCodeAt(i);
    out[i * 2] = code & 0xff;
    out[i * 2 + 1] = code >>> 8;
  }
  return out;
}

export async function deriveKekWeb(
  masterPassword: string,
  saltBase64: string,
  params: WebVaultKdfParams
): Promise<Uint8Array> {
  const salt = base64ToBytes(saltBase64);
  return argon2id({
    password: utf8Bytes(masterPassword),
    salt,
    parallelism: Math.max(1, params.p || 1),
    iterations: Math.max(1, params.t || 3),
    memorySize: Math.max(8, params.m || 65536),
    hashLength: 32,
    outputType: 'binary',
  });
}

export async function deriveKekWebUtf16Le(
  masterPassword: string,
  saltBase64: string,
  params: WebVaultKdfParams
): Promise<Uint8Array> {
  const salt = base64ToBytes(saltBase64);
  return argon2id({
    password: utf16leBytes(masterPassword),
    salt,
    parallelism: Math.max(1, params.p || 1),
    iterations: Math.max(1, params.t || 3),
    memorySize: Math.max(8, params.m || 65536),
    hashLength: 32,
    outputType: 'binary',
  });
}

export async function wrapKeyWeb(wrappingKeyBytes: Uint8Array, targetKeyBytes: Uint8Array, aad: string): Promise<string> {
  const key = await crypto.subtle.importKey('raw', toArrayBuffer(wrappingKeyBytes), { name: 'AES-GCM' }, false, ['encrypt']);
  const nonce = crypto.getRandomValues(new Uint8Array(12));
  const cipherBuf = await crypto.subtle.encrypt(
    { name: 'AES-GCM', iv: toArrayBuffer(nonce), additionalData: toArrayBuffer(utf8Bytes(aad)), tagLength: 128 },
    key,
    toArrayBuffer(targetKeyBytes)
  );
  const cipherAndTag = new Uint8Array(cipherBuf);
  const combined = new Uint8Array(12 + cipherAndTag.length);
  combined.set(nonce, 0);
  combined.set(cipherAndTag, 12);
  return bytesToBase64(combined);
}

export async function unwrapKeyWeb(wrappingKeyBytes: Uint8Array, wrappedBase64: string, aad: string): Promise<Uint8Array> {
  const combined = base64ToBytes(wrappedBase64);
  if (combined.length !== 12 + 32 + 16) throw new Error('Neispravan format omotanog ključa.');
  const nonce = combined.slice(0, 12);
  const cipherAndTag = combined.slice(12);
  const key = await crypto.subtle.importKey('raw', toArrayBuffer(wrappingKeyBytes), { name: 'AES-GCM' }, false, ['decrypt']);
  const plainBuf = await crypto.subtle.decrypt(
    { name: 'AES-GCM', iv: toArrayBuffer(nonce), additionalData: toArrayBuffer(utf8Bytes(aad)), tagLength: 128 },
    key,
    toArrayBuffer(cipherAndTag)
  );
  return new Uint8Array(plainBuf);
}

export class WrongVaultPasswordError extends Error {
  constructor(message = 'Pogrešna lozinka Sefa.') {
    super(message);
    this.name = 'WrongVaultPasswordError';
  }
}

function isAesDecryptAuthError(err: unknown): boolean {
  if (!err || typeof err !== 'object') return false;
  const name = 'name' in err ? String((err as { name?: unknown }).name) : '';
  return name === 'OperationError';
}

/**
 * Unwraps the Vault Key (VK) using standard UTF-8 Argon2id first, transparently falling back
 * to UTF-16LE (for vaults created on older .NET NSec desktop builds) and NFC Unicode form
 * (for mobile keyboards that emit NFD-decomposed diacritics).
 * Throws WrongVaultPasswordError only on AES-GCM authentication mismatch; surfaces WASM/WebCrypto
 * runtime errors directly so mobile diagnostics are never masked.
 */
export async function unwrapVaultKeyWithPasswordWeb(
  masterPassword: string,
  saltBase64: string,
  wrappedBase64: string,
  params: WebVaultKdfParams
): Promise<Uint8Array> {
  if (!globalThis.crypto?.subtle) {
    throw new Error('Browser ne podržava WebCrypto SubtleCrypto (potreban je HTTPS).');
  }

  const variants: string[] = [masterPassword];
  const nfc = masterPassword.normalize('NFC');
  if (nfc !== masterPassword) variants.push(nfc);

  for (const candidate of variants) {
    for (const derive of [deriveKekWeb, deriveKekWebUtf16Le]) {
      let kek: Uint8Array;
      try {
        kek = await derive(candidate, saltBase64, params);
      } catch (err) {
        const msg = err instanceof Error ? `${err.name}: ${err.message}` : String(err);
        throw new Error(`Argon2id/WASM greška (${msg})`);
      }

      try {
        return await unwrapKeyWeb(kek, wrappedBase64, WRAP_VK_PASSWORD_AAD);
      } catch (err) {
        if (!isAesDecryptAuthError(err)) {
          throw err;
        }
      } finally {
        kek.fill(0);
      }
    }
  }

  throw new WrongVaultPasswordError();
}

/**
 * Encrypts a VaultPayload using exact binary format shared with .NET VaultCrypto (AC-11):
 * Base64(ciphertext || tag), 12-byte random nonce, AAD = UTF8(itemId + "|" + keyVersion).
 */
export async function encryptVaultItemWeb(
  vkBytes: Uint8Array,
  itemId: string,
  keyVersion: number,
  payload: WebVaultPayload
): Promise<{ payloadEncrypted: string; nonce: string }> {
  const key = await crypto.subtle.importKey('raw', toArrayBuffer(vkBytes), { name: 'AES-GCM' }, false, ['encrypt']);
  const nonce = crypto.getRandomValues(new Uint8Array(12));
  const aad = utf8Bytes(`${itemId}|${keyVersion}`);
  const plaintext = utf8Bytes(JSON.stringify(payload));
  const cipherBuf = await crypto.subtle.encrypt(
    { name: 'AES-GCM', iv: toArrayBuffer(nonce), additionalData: toArrayBuffer(aad), tagLength: 128 },
    key,
    toArrayBuffer(plaintext)
  );
  return {
    payloadEncrypted: bytesToBase64(new Uint8Array(cipherBuf)),
    nonce: bytesToBase64(nonce),
  };
}

export async function decryptVaultItemWeb(
  vkBytes: Uint8Array,
  itemId: string,
  keyVersion: number,
  payloadEncryptedBase64: string,
  nonceBase64: string
): Promise<WebVaultPayload> {
  const key = await crypto.subtle.importKey('raw', toArrayBuffer(vkBytes), { name: 'AES-GCM' }, false, ['decrypt']);
  const nonce = base64ToBytes(nonceBase64);
  const cipherAndTag = base64ToBytes(payloadEncryptedBase64);
  const aad = utf8Bytes(`${itemId}|${keyVersion}`);
  const plainBuf = await crypto.subtle.decrypt(
    { name: 'AES-GCM', iv: toArrayBuffer(nonce), additionalData: toArrayBuffer(aad), tagLength: 128 },
    key,
    toArrayBuffer(cipherAndTag)
  );
  return JSON.parse(new TextDecoder().decode(plainBuf)) as WebVaultPayload;
}

export function generateWebPassword(length = 20): string {
  const chars = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_=+?';
  const rand = crypto.getRandomValues(new Uint32Array(length));
  let out = '';
  for (let i = 0; i < length; i++) out += chars[rand[i] % chars.length];
  return out;
}
