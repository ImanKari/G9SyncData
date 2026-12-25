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

  it('grows in the middle of a file only on a rate that is known and twice as good, and remembers for the next one', () => {
    const size = new FileMessageSize();
    expect(size.better).toBeNull();
    size.bytes = 32 * KB;
    stream(size, 5000, 4);
    expect(size.better).toBeNull(); // three messages: too little to judge
    stream(size, 15);
    expect(size.better).toBeNull(); // 60 KB in four seconds: not twice as much
    stream(size, 20);
    expect(size.better).toBe(64 * KB);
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

  /** Messages of the size's own at `rate` KB/s in the running stream until larger ones are worth it; -1 = not within 200. */
  const until = (size: FileMessageSize, rate: number): number => {
    for (let i = 1; i <= 200; i++) {
      size.arrived(size.bytes, (size.bytes / (rate * KB)) * 1000);
      if (size.better !== null) return i;
    }
    return -1;
  };

  it('a link that improves is noticed after a few messages, however long it was slow', () => {
    for (const slow of [1, 20, 500]) {
      const size = new FileMessageSize();
      size.bytes = 16 * KB;
      stream(size, 4, slow, 16 * KB);
      expect(until(size, 1000)).toBeLessThanOrEqual(6);
      expect(size.better).not.toBeNull();
    }
  });

  it('one fast message between slow ones is not a better link, and one slow one takes the proof back', () => {
    const size = new FileMessageSize();
    size.bytes = 16 * KB;
    size.begin();
    for (let i = 0; i < 100; i++) {
      size.arrived(16 * KB, i % 4 === 0 ? 5 : 5500);
      expect(size.better).toBeNull();
    }
  });

  it('a growth the link breaks needs eight times the proof the next time, until a file ends well', () => {
    const size = new FileMessageSize();
    const needed: number[] = [];
    for (let i = 0; i < 3; i++) {
      size.bytes = 16 * KB;
      stream(size, 4, 6, 16 * KB);
      needed.push(until(size, 20));
      size.grow(64 * KB);
      size.begin();
      size.failed(); // the first message never came
    }
    expect(needed[1]! - needed[0]!).toBe(28); // 512 KB instead of 64
    expect(needed[2]).toBe(-1); // 4 MB: not within 200 messages
    size.finished();
    size.bytes = 16 * KB;
    stream(size, 4, 6, 16 * KB);
    expect(until(size, 20)).toBe(needed[0]);
  });

  it('a break without a growth before it costs no extra proof', () => {
    const size = new FileMessageSize();
    for (let i = 0; i < 5; i++) {
      size.begin();
      size.failed();
    }
    size.begin();
    size.arrived(1, 1);
    expect(until(size, 1000)).toBe(4);
  });

  it('starts with what an earlier life of the app learned, and with nothing it would not choose itself', () => {
    for (const [kept, expected] of [[16, 16], [32, 32], [256, 256], [512, 0], [8, 0], [17, 0], [0, 0], [-16, 0], [1e9, 0], [NaN, 0]] as const) {
      const size = new FileMessageSize();
      size.restore(kept * KB);
      expect([kept, size.bytes]).toEqual([kept, expected * KB]);
    }
    const none = new FileMessageSize();
    none.restore(null);
    expect(none.bytes).toBe(0);
  });

  it('ignores a clock that went backwards and a message without bytes', () => {
    const size = new FileMessageSize();
    size.bytes = 16 * KB;
    size.begin();
    size.arrived(16 * KB, 10);
    for (const [bytes, ms] of [[16 * KB, -1], [16 * KB, NaN], [0, 10]] as const) size.arrived(bytes, ms);
    expect(size.rate).toBeNull();
    for (let i = 0; i < 4; i++) size.arrived(16 * KB, 0); // no time at all: as fast as it gets, never a division by zero
    expect(size.better).toBe(0);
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

  const at = (i: number, of: number, from: number, sha: string | null, index = 3): G9DtSyncChunk => {
    const chunk = part(i, of, index);
    return { ...chunk, file: { ...chunk.file!, at: from, manifest: i === 0 && sha !== null ? ({ fileId: 'f', sha256: sha } as never) : null, ...(of === 1 ? { part: 0, parts: 0 } : {}) } };
  };
  const begun = (): FileSegmentParts => {
    const parts = new FileSegmentParts();
    parts.join(at(0, 3, 0, 'aa'));
    parts.join(at(1, 3, 0, 'aa'));
    return parts;
  };

  it('what arrived before a break is named, and the next stream goes on behind it', () => {
    for (const rest of [1, 2, 3]) {
      const parts = begun();
      expect([parts.held(3), parts.bytes]).toEqual(['aa:3:4', 4]);
      for (let i = 0; i < rest - 1; i++) expect(parts.join(at(i, rest, 4, 'aa'))).toBeNull();
      const whole = parts.join(at(rest - 1, rest, 4, 'aa'))!;
      expect(whole.payload!.length).toBe(4 + 2 * rest);
      expect(Array.from(whole.payload!.subarray(0, 6))).toEqual([3, 0, 3, 1, 3, 0]);
      expect([whole.file!.manifest?.sha256, parts.carried, parts.bytes]).toEqual(['aa', true, 0]);
      parts.join(at(0, 1, 0, null, 4)); // the next segment came in one stream
      expect(parts.carried).toBe(false);
    }
  });

  it('two breaks in one segment: both pieces count', () => {
    const parts = begun();
    parts.held(3);
    parts.join(at(0, 5, 4, 'aa'));
    expect(parts.held(3)).toBe('aa:3:6');
    expect(parts.join(at(0, 1, 6, 'aa'))!.payload!.length).toBe(8);
  });

  it('a server that starts the segment again, or another segment to go on with, drops what is held', () => {
    const again = begun();
    again.held(3);
    expect(again.join(at(0, 2, 0, 'aa'))).toBeNull();
    expect(again.join(at(1, 2, 0, 'aa'))!.payload!.length).toBe(4);
    expect(again.carried).toBe(false);
    const whole = begun();
    const chunk = at(0, 1, 0, 'bb');
    expect(whole.join(chunk)).toBe(chunk);
    const other = begun();
    expect([other.held(4), other.bytes, other.held(3)]).toEqual([null, 0, null]);
  });

  it('never goes on with another build, another place or another segment', () => {
    for (const wrong of [at(0, 2, 4, 'bb'), at(0, 2, 2, 'aa'), at(0, 2, 6, 'aa'), at(0, 2, 4, 'aa', 4), at(1, 2, 4, 'aa')]) {
      const parts = begun();
      parts.held(3);
      if (wrong.file!.part === 1) parts.join(at(0, 3, 4, 'aa')); // part 1 of a stream whose part 1 was already taken
      if (wrong.file!.part === 1) parts.join(wrong);
      expect(() => parts.join(wrong)).toThrow(/out of order/);
      expect(parts.bytes).toBe(0);
    }
    expect(() => new FileSegmentParts().join(at(0, 1, 4, 'aa'))).toThrow(/out of order/);
  });

  it('a segment whose file was never named is not carried over', () => {
    const parts = new FileSegmentParts();
    parts.join(at(0, 3, 0, null));
    expect(parts.held(3)).toBeNull();
  });
});
