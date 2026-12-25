import { describe, expect, it } from 'vitest';
import { FileMessageSize, FileSegmentParts } from '../src/client/fileMessages.js';
import type { G9DtSyncChunk } from '../src/protocol/dtos.js';

// ADR-0111 (1.7.0): the size of a snapshot file's messages follows the link. .NET twin: G9CFileMessages.cs, the same numbers.

const KB = 1024;
/** One stream: `sizes` bytes arrive one after the other at `rate` KB/s; the first message only opens it. */
const stream = (size: FileMessageSize, rate: number, count = 6, bytes = 32 * KB): void => {
  size.begin();
  for (let i = 0; i < count; i++) size.arrived(bytes, i === 0 ? 60_000 : (bytes / (rate * KB)) * 1000);
};

describe('the size of a snapshot file’s messages', () => {
  it('is whole until a stream breaks, then a quarter each time nothing arrives, never under 16 KB', () => {
    const size = new FileMessageSize();
    expect(size.bytes).toBe(0);
    const seen: number[] = [];
    for (let i = 0; i < 5; i++) {
      size.begin();
      size.arrived(300 * KB, 9000); // the first message says nothing: the server may have been building the file
      size.failed();
      seen.push(size.bytes / KB);
    }
    expect(seen).toEqual([128, 32, 16, 16, 16]);
  });

  it('takes the measured rate when there is one: about four seconds a message', () => {
    for (const [rate, expected] of [[1, 16], [10, 32], [20, 64], [70, 256], [127, 256]] as const) {
      const size = new FileMessageSize();
      stream(size, rate);
      size.failed();
      expect(size.bytes / KB).toBe(expected);
    }
  });

  it('is not made smaller by a break on a fast link, nor larger by a break', () => {
    const size = new FileMessageSize();
    stream(size, 5000);
    size.failed();
    expect(size.bytes).toBe(0);
    size.bytes = 32 * KB;
    stream(size, 60);
    size.failed();
    expect(size.bytes).toBe(32 * KB);
  });

  it('grows in the middle of a file only on a rate that is known and four times better, and remembers for the next one', () => {
    const size = new FileMessageSize();
    expect(size.better).toBeNull();
    size.bytes = 32 * KB;
    stream(size, 5000, 2);
    expect(size.better).toBeNull(); // 32 KB seen: too little to judge
    stream(size, 20);
    expect(size.better).toBeNull(); // 64 KB would fit: not worth asking again
    stream(size, 40);
    expect(size.better).toBe(128 * KB);
    stream(size, 5000);
    expect(size.better).toBe(0);
    size.finished();
    expect(size.bytes).toBe(0);
    stream(size, 12);
    size.finished();
    expect(size.bytes).toBe(32 * KB);
  });
});

describe('the parts of a segment', () => {
  const part = (i: number, of: number, index = 3): G9DtSyncChunk => ({
    sequence: i,
    payload: new Uint8Array([index, i]),
    rowCount: i === of - 1 ? 9 : 0,
    isFinal: false,
    continuation: i === of - 1 ? { partIndex: 0, afterKey: 'seg:x:4', nextSequence: 9 } : null,
    file: { fileId: 'f', index, offset: 0, length: 6, sha256: 's', manifest: i === 0 ? ({ fileId: 'f' } as never) : null, part: i, parts: of },
  });

  it('become the segment with its manifest, rows and resume point; anything else passes as it came', () => {
    const parts = new FileSegmentParts();
    expect(parts.join(part(0, 3))).toBeNull();
    expect(parts.join(part(1, 3))).toBeNull();
    const whole = parts.join(part(2, 3))!;
    expect(Array.from(whole.payload!)).toEqual([3, 0, 3, 1, 3, 2]);
    expect([whole.rowCount, whole.continuation?.afterKey, whole.file?.manifest?.fileId, whole.file?.parts]).toEqual([9, 'seg:x:4', 'f', 3]);
    for (const chunk of [{ sequence: 1, rowCount: 0, isFinal: true }, { ...part(0, 1), file: { ...part(0, 1).file!, part: 0, parts: 0 } }] as G9DtSyncChunk[]) expect(parts.join(chunk)).toBe(chunk);
  });

  it('a missing, repeated or foreign part is a retryable failure, never a wrong segment', () => {
    for (const wrong of [part(2, 3), part(0, 3), part(1, 3, 4)]) {
      const parts = new FileSegmentParts();
      parts.join(part(0, 3));
      if (wrong.file!.part === 0) expect(parts.join(wrong)).toBeNull(); // a new start
      else expect(() => parts.join(wrong)).toThrow(/out of order/);
    }
    expect(() => new FileSegmentParts().join(part(1, 3))).toThrow(/out of order/);
  });
});
