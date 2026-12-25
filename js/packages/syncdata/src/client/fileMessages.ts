// How large the messages of a snapshot file are (1.7.0, ADR-0111). Twin of G9SyncData.Client/Runs/G9CFileMessages.cs.
import { G9SyncErrorCodes, G9SyncException } from '../abstractions/errors.js';
import type { G9DtSyncChunk } from '../protocol/dtos.js';

/** The smallest message asked for, the first size after a whole segment failed without a word, and the size from which on it comes whole. */
const SMALLEST = 16 * 1024;
const FIRST_STEP = 128 * 1024;
const WHOLE_FROM = 512 * 1024;
/** A message should take about this long: far inside the 30 s after which a connection that receives nothing complete is given up. */
const MESSAGE_SECONDS = 4;
/** Bytes a rate is judged on before the stream is asked for again in larger messages. */
const JUDGED_ON = 64 * 1024;

/**
 * The size this device asks for: whole segments (0) on a link that carries them, since every message costs a slow phone time of its own;
 * smaller ones once a stream broke, by the rate it measured or, when nothing arrived, a quarter each time. Kept for the engine's life, so
 * the next download starts with what the last one learned.
 */
export class FileMessageSize {
  /** Bytes per message to ask for; 0 = whole segments. */
  bytes = 0;
  private _received = 0;
  private _waitedMs = 0;
  private _seen = 0;

  /** A new stream: its rate is its own. */
  begin(): void {
    this._received = 0;
    this._waitedMs = 0;
    this._seen = 0;
  }

  /** A message of a file arrived after `waitedMs`. The first one waited for the server too (it may still build the file): not counted. */
  arrived(bytes: number, waitedMs: number): void {
    if (this._seen++ === 0) return;
    this._received += bytes;
    this._waitedMs += Math.max(0, waitedMs);
  }

  /** Bytes a second, or null before a second message arrived. */
  get rate(): number | null {
    return this._received === 0 ? null : (this._received * 1000) / Math.max(1, this._waitedMs);
  }

  /** The stream broke while a file was coming. Never larger; as it was when the link was fast (then the size was not the reason). */
  failed(): void {
    const rate = this.rate;
    if (rate === null) this.bytes = this.bytes === 0 ? FIRST_STEP : Math.max(SMALLEST, Math.floor(this.bytes / 4));
    else {
      const fit = fitting(rate);
      if (fit !== 0) this.bytes = this.bytes === 0 ? fit : Math.min(this.bytes, fit);
    }
  }

  /** The size worth asking for again in the middle of a file, or null: at least four times this one, on a rate that is known. */
  get better(): number | null {
    const rate = this.rate;
    if (this.bytes === 0 || rate === null || this._received < JUDGED_ON) return null;
    const fit = fitting(rate);
    return fit === 0 || fit >= this.bytes * 4 ? fit : null;
  }

  /** The stream ended well: the next one starts with what fits this link. */
  finished(): void {
    if (this.rate !== null) this.bytes = fitting(this.rate);
  }
}

function fitting(rate: number): number {
  const bytes = Math.pow(2, Math.floor(Math.log2(Math.max(1, rate * MESSAGE_SECONDS))));
  return bytes >= WHOLE_FROM ? 0 : Math.max(SMALLEST, bytes);
}

/** Puts the parts of a segment together again, in memory: a segment is checked and written as a whole. */
export class FileSegmentParts {
  private _first: G9DtSyncChunk | null = null;
  private _payloads: Uint8Array[] = [];

  /** The chunk to stage - as it came, or the whole segment with its last part - or null while parts are missing. */
  join(chunk: G9DtSyncChunk): G9DtSyncChunk | null {
    const file = chunk.file;
    if (!file || !((file.parts ?? 0) > 1)) return chunk;
    const part = file.part ?? 0;
    if (part === 0) {
      this._first = chunk;
      this._payloads = [];
    }
    const first = this._first?.file;
    if (!first || !chunk.payload || first.fileId !== file.fileId || first.index !== file.index || this._payloads.length !== part) {
      throw new G9SyncException(G9SyncErrorCodes.NetworkFailure, `Part ${part} of segment ${file.index} of snapshot file ${file.fileId} arrived out of order.`, { retryable: true });
    }
    this._payloads.push(chunk.payload);
    if (part < (file.parts as number) - 1) return null;
    const payload = new Uint8Array(this._payloads.reduce((n, p) => n + p.length, 0));
    let at = 0;
    for (const p of this._payloads) {
      payload.set(p, at);
      at += p.length;
    }
    this._first = null;
    this._payloads = [];
    return { ...chunk, payload, file: { ...file, manifest: first.manifest ?? null } };
  }
}
