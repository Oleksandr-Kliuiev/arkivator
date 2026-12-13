// The server still parses the full MIME on every actual upload. Only use a
// simple unambiguous outer Message-ID as an optional early conflict hint.
function messageId(mail: Uint8Array<ArrayBuffer>): string | undefined {
  const head = new TextDecoder("latin1").decode(mail.subarray(0, 65536));
  const stop = head.search(/\r?\n\r?\n/);
  if (stop < 0) return;
  const lines = head.slice(0, stop).replace(/\r?\n[ \t]+/g, " ").split(/\r?\n/);
  const ids = lines.filter(line => /^message-id:/i.test(line));
  if (ids.length !== 1) return;
  const value = /^message-id:[ \t]*<([\x21-\x7e]{3,998})>[ \t]*$/i.exec(ids[0])?.[1];
  if (value && /^[^<>@]+@[^<>@]+$/.test(value)) return value;
}

async function hash(bytes: Uint8Array<ArrayBuffer>) {
  const result = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes));
  return Array.from(result, byte => byte.toString(16).padStart(2, "0")).join("").toUpperCase();
}

export async function fingerprint(mail: Uint8Array<ArrayBuffer>) {
  if (!globalThis.crypto?.subtle) return;
  try {
    const id = messageId(mail);
    const digest = await hash(mail);
    const messageIdHash = id ? await hash(new TextEncoder().encode(id)) : undefined;
    return { digest, messageIdHash };
  } catch {
    // Hosts without working Web Crypto retain the normal server-side checks.
    return;
  }
}
