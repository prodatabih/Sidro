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

export async function deriveKekWeb(
  masterPassword: string,
  saltBase64: string,
  params: WebVaultKdfParams
): Promise<Uint8Array> {
  const salt = base64ToBytes(saltBase64);
  return argon2id({
    password: masterPassword,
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
