// How large the messages of a snapshot file are (1.7.0, ADR-0111; ADR-0112). Twin of G9SyncData.Client/Runs/G9CFileMessages.cs.
import { G9SyncErrorCodes, G9SyncException } from '../abstractions/errors.js';
import type { G9DtSnapshotFileManifest, G9DtSyncChunk } from '../protocol/dtos.js';

/** The smallest message asked for, the first size after a whole segment failed without a word, and the size from which on it comes whole. */
const SMALLEST = 16 * 1024;
const FIRST_STEP = 128 * 1024;
const WHOLE_FROM = 512 * 1024;
/** A message should take about this long: far inside the 30 s after which a connection that receives nothing complete is given up. */
const MESSAGE_SECONDS = 4;
/** The rate is that of the last messages, so a link that changes is noticed after as many. */
const WINDOW = 4;
/** Bytes that must come at a better rate, one after the other, before larger messages are asked for; and what each regret multiplies it by. */
const PROOF_BYTES = 64 * 1024;
const REGRET = 8;

/**
 * The size this device asks for: whole segments (0) on a link that carries them, since every message costs a slow phone time of its own;
 * smaller ones once a stream broke, by the rate of the last messages or, when nothing arrived, a quarter each time; larger ones when twice
 * as much fits. A growth the link then breaks makes the next one need eight times the proof, so a link that swings does not swing the size.
 */
export class FileMessageSize {
  /** Bytes per message to ask for; 0 = whole segments. */
  bytes = 0;
  private _recent: { bytes: number; ms: number }[] = [];
  private _seen = 0;
  private _good = 0;
  private _proof = PROOF_BYTES;
  private _grew = false;

  /** What an earlier life of the app learned: a size this class would choose itself, or nothing. */
  restore(bytes: number | null): void {
    if (bytes !== null && bytes >= SMALLEST && bytes < WHOLE_FROM && Number.isInteger(Math.log2(bytes))) this.bytes = bytes;
  }

  /** A new stream: its rate is its own. */
  begin(): void {
    this._recent = [];
    this._seen = 0;
    this._good = 0;
  }

  /** A message of a file arrived after `waitedMs`. The first one waited for the server too (it may still build the file): not counted. */
  arrived(bytes: number, waitedMs: number): void {
    // A clock set back in between says nothing about the link.
    if (this._seen++ === 0 || !(waitedMs >= 0) || bytes <= 0) return;
    this._recent.push({ bytes, ms: waitedMs });
    if (this._recent.length > WINDOW) this._recent.shift();
    this._good = this.fitsTwice() ? this._good + bytes : 0;
  }

  /** Bytes a second over the last messages, or null before a second message arrived. */
  get rate(): number | null {
    if (this._recent.length === 0) return null;
    let bytes = 0;
    let ms = 0;
    for (const m of this._recent) {
      bytes += m.bytes;
      ms += m.ms;
    }
    return (bytes * 1000) / Math.max(1, ms);
  }

  /** The stream broke while a file was coming. Never larger; as it was when the link was fast (then the size was not the reason). */
  failed(): void {
    const rate = this.rate;
    if (rate === null) this.bytes = this.bytes === 0 ? FIRST_STEP : Math.max(SMALLEST, Math.floor(this.bytes / 4));
    else {
      const fit = fitting(rate);
      if (fit !== 0) this.bytes = this.bytes === 0 ? fit : Math.min(this.bytes, fit);
    }
    if (this._grew) this._proof *= REGRET;
    this._grew = false;
  }

  /** The size worth asking for again in the middle of a file, or null: at least twice this one, proven by the last messages. */
  get better(): number | null {
    const rate = this.rate;
    return rate !== null && this._recent.length === WINDOW && this._good >= this._proof && this.fitsTwice() ? fitting(rate) : null;
  }

  grow(bytes: number): void {
    this.bytes = bytes;
    this._grew = true;
  }

  /** The stream ended well: the next one starts with what fits this link. */
  finished(): void {
    if (this.rate !== null) this.bytes = fitting(this.rate);
    this._proof = PROOF_BYTES;
    this._grew = false;
  }

  private fitsTwice(): boolean {
    const rate = this.rate;
    if (this.bytes === 0 || rate === null) return false;
    const fit = fitting(rate);
    return fit === 0 || fit >= this.bytes * 2;
  }
}

function fitting(rate: number): number {
  const bytes = Math.pow(2, Math.floor(Math.log2(Math.max(1, rate * MESSAGE_SECONDS))));
  return bytes >= WHOLE_FROM ? 0 : Math.max(SMALLEST, bytes);
}

/**
 * Puts the parts of a segment together again, in memory: a segment is checked and written as a whole. What arrived of a segment when the
 * stream broke is kept for the next one ({@link held}): on a link that never lives as long as a segment takes, that is the only way on.
 */
export class FileSegmentParts {
  /** The last segment was joined from two streams: when it fails its check, the server's bytes had changed in between - ask for it again. */
  carried = false;
  private _segment: { fileId: string; index: number; sha256: string | null; manifest: G9DtSnapshotFileManifest | null } | null = null;
  private _manifest: string | null = null;
  private _payloads: Uint8Array[] = [];
  private _next = 0;

  /** Compressed bytes held of a segment that is not complete. */
  get bytes(): number {
    return this._segment === null ? 0 : this._payloads.reduce((n, p) => n + p.length, 0);
  }

  /** `<file sha256>:<segment>:<bytes>` for a stream that starts at segment `index`; what is held of another one is dropped. */
  held(index: number): string | null {
    const segment = this._segment;
    if (segment === null || segment.sha256 === null || segment.index !== index || this.bytes === 0) {
      this.clear();
      return null;
    }
    return `${segment.sha256}:${index}:${this.bytes}`;
  }

  clear(): void {
    this._segment = null;
    this._payloads = [];
    this._next = 0;
    this.carried = false;
  }

  /** The chunk to stage - as it came, or the whole segment with its last part - or null while parts are missing. */
  join(chunk: G9DtSyncChunk): G9DtSyncChunk | null {
    const file = chunk.file;
    if (!file) return chunk;
    if (file.manifest) this._manifest = file.manifest.sha256;
    const at = file.at ?? 0;
    const parts = Math.max(1, file.parts ?? 0);
    const part = file.part ?? 0;
    if (parts === 1 && at === 0) {
      this.clear();
      return chunk;
    }
    if (part === 0 && at === 0) {
      this.clear();
      this._segment = { fileId: file.fileId, index: file.index, sha256: this._manifest, manifest: file.manifest ?? null };
    }
    const segment = this._segment;
    const follows = part === 0 ? at === this.bytes && (at === 0 || segment?.sha256 === this._manifest) : part === this._next;
    if (!segment || !chunk.payload || segment.fileId !== file.fileId || segment.index !== file.index || !follows) {
      this.clear();
      throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, `Part ${part} of segment ${file.index} of snapshot file ${file.fileId} arrived out of order.`, { retryable: true });
    }
    if (part === 0 && at > 0) this.carried = true;
    segment.manifest = file.manifest ?? segment.manifest;
    this._payloads.push(chunk.payload);
    this._next = part + 1;
    if (part < parts - 1) return null;
    const payload = new Uint8Array(this.bytes);
    let offset = 0;
    for (const p of this._payloads) {
      payload.set(p, offset);
      offset += p.length;
    }
    const carried = this.carried;
    this.clear();
    this.carried = carried;
    // The manifest came with the first part of the stream that began the file.
    return { ...chunk, payload, file: { ...file, manifest: file.manifest ?? segment.manifest } };
  }
}
