// One-shot MD5 (RFC 1321), the twin of G9SyncData.Abstractions/G9CMd5.cs: the reconciliation hash's bucketing
// function (ADR-0012), not a security boundary. Lynx has no WebCrypto (and WebCrypto has no MD5).
//
// The 64 steps are unrolled with their constants inline and the state kept in locals (1.5.28, ADR-0086): a phone's JavaScript is an
// interpreter (PrimJS; Hermes without JIT), where every array read, switch and loop test is a dispatched instruction - the looped form
// cost 6.6 us a hash under V8's interpreter (no JIT), this one 4.0 us. A device hashes every row it holds at its first reconciliation.
// Step i updates a, d, c, b in turn with RFC 1321's constants; test/protocol.test.ts checks it against node:crypto at every length 0..299.

let h0 = 0;
let h1 = 0;
let h2 = 0;
let h3 = 0;
const TAIL = new Uint8Array(128);

function block(x: Uint8Array, o: number): void {
  const m0 = (x[o] as number) | ((x[o + 1] as number) << 8) | ((x[o + 2] as number) << 16) | ((x[o + 3] as number) << 24);
  const m1 = (x[o + 4] as number) | ((x[o + 5] as number) << 8) | ((x[o + 6] as number) << 16) | ((x[o + 7] as number) << 24);
  const m2 = (x[o + 8] as number) | ((x[o + 9] as number) << 8) | ((x[o + 10] as number) << 16) | ((x[o + 11] as number) << 24);
  const m3 = (x[o + 12] as number) | ((x[o + 13] as number) << 8) | ((x[o + 14] as number) << 16) | ((x[o + 15] as number) << 24);
  const m4 = (x[o + 16] as number) | ((x[o + 17] as number) << 8) | ((x[o + 18] as number) << 16) | ((x[o + 19] as number) << 24);
  const m5 = (x[o + 20] as number) | ((x[o + 21] as number) << 8) | ((x[o + 22] as number) << 16) | ((x[o + 23] as number) << 24);
  const m6 = (x[o + 24] as number) | ((x[o + 25] as number) << 8) | ((x[o + 26] as number) << 16) | ((x[o + 27] as number) << 24);
  const m7 = (x[o + 28] as number) | ((x[o + 29] as number) << 8) | ((x[o + 30] as number) << 16) | ((x[o + 31] as number) << 24);
  const m8 = (x[o + 32] as number) | ((x[o + 33] as number) << 8) | ((x[o + 34] as number) << 16) | ((x[o + 35] as number) << 24);
  const m9 = (x[o + 36] as number) | ((x[o + 37] as number) << 8) | ((x[o + 38] as number) << 16) | ((x[o + 39] as number) << 24);
  const m10 = (x[o + 40] as number) | ((x[o + 41] as number) << 8) | ((x[o + 42] as number) << 16) | ((x[o + 43] as number) << 24);
  const m11 = (x[o + 44] as number) | ((x[o + 45] as number) << 8) | ((x[o + 46] as number) << 16) | ((x[o + 47] as number) << 24);
  const m12 = (x[o + 48] as number) | ((x[o + 49] as number) << 8) | ((x[o + 50] as number) << 16) | ((x[o + 51] as number) << 24);
  const m13 = (x[o + 52] as number) | ((x[o + 53] as number) << 8) | ((x[o + 54] as number) << 16) | ((x[o + 55] as number) << 24);
  const m14 = (x[o + 56] as number) | ((x[o + 57] as number) << 8) | ((x[o + 58] as number) << 16) | ((x[o + 59] as number) << 24);
  const m15 = (x[o + 60] as number) | ((x[o + 61] as number) << 8) | ((x[o + 62] as number) << 16) | ((x[o + 63] as number) << 24);
  let a = h0;
  let b = h1;
  let c = h2;
  let d = h3;
  let t: number;
  t = (a + ((b & c) | (~b & d)) + -680876936 + m0) | 0;
  a = (b + ((t << 7) | (t >>> 25))) | 0;
  t = (d + ((a & b) | (~a & c)) + -389564586 + m1) | 0;
  d = (a + ((t << 12) | (t >>> 20))) | 0;
  t = (c + ((d & a) | (~d & b)) + 606105819 + m2) | 0;
  c = (d + ((t << 17) | (t >>> 15))) | 0;
  t = (b + ((c & d) | (~c & a)) + -1044525330 + m3) | 0;
  b = (c + ((t << 22) | (t >>> 10))) | 0;
  t = (a + ((b & c) | (~b & d)) + -176418897 + m4) | 0;
  a = (b + ((t << 7) | (t >>> 25))) | 0;
  t = (d + ((a & b) | (~a & c)) + 1200080426 + m5) | 0;
  d = (a + ((t << 12) | (t >>> 20))) | 0;
  t = (c + ((d & a) | (~d & b)) + -1473231341 + m6) | 0;
  c = (d + ((t << 17) | (t >>> 15))) | 0;
  t = (b + ((c & d) | (~c & a)) + -45705983 + m7) | 0;
  b = (c + ((t << 22) | (t >>> 10))) | 0;
  t = (a + ((b & c) | (~b & d)) + 1770035416 + m8) | 0;
  a = (b + ((t << 7) | (t >>> 25))) | 0;
  t = (d + ((a & b) | (~a & c)) + -1958414417 + m9) | 0;
  d = (a + ((t << 12) | (t >>> 20))) | 0;
  t = (c + ((d & a) | (~d & b)) + -42063 + m10) | 0;
  c = (d + ((t << 17) | (t >>> 15))) | 0;
  t = (b + ((c & d) | (~c & a)) + -1990404162 + m11) | 0;
  b = (c + ((t << 22) | (t >>> 10))) | 0;
  t = (a + ((b & c) | (~b & d)) + 1804603682 + m12) | 0;
  a = (b + ((t << 7) | (t >>> 25))) | 0;
  t = (d + ((a & b) | (~a & c)) + -40341101 + m13) | 0;
  d = (a + ((t << 12) | (t >>> 20))) | 0;
  t = (c + ((d & a) | (~d & b)) + -1502002290 + m14) | 0;
  c = (d + ((t << 17) | (t >>> 15))) | 0;
  t = (b + ((c & d) | (~c & a)) + 1236535329 + m15) | 0;
  b = (c + ((t << 22) | (t >>> 10))) | 0;
  t = (a + ((d & b) | (~d & c)) + -165796510 + m1) | 0;
  a = (b + ((t << 5) | (t >>> 27))) | 0;
  t = (d + ((c & a) | (~c & b)) + -1069501632 + m6) | 0;
  d = (a + ((t << 9) | (t >>> 23))) | 0;
  t = (c + ((b & d) | (~b & a)) + 643717713 + m11) | 0;
  c = (d + ((t << 14) | (t >>> 18))) | 0;
  t = (b + ((a & c) | (~a & d)) + -373897302 + m0) | 0;
  b = (c + ((t << 20) | (t >>> 12))) | 0;
  t = (a + ((d & b) | (~d & c)) + -701558691 + m5) | 0;
  a = (b + ((t << 5) | (t >>> 27))) | 0;
  t = (d + ((c & a) | (~c & b)) + 38016083 + m10) | 0;
  d = (a + ((t << 9) | (t >>> 23))) | 0;
  t = (c + ((b & d) | (~b & a)) + -660478335 + m15) | 0;
  c = (d + ((t << 14) | (t >>> 18))) | 0;
  t = (b + ((a & c) | (~a & d)) + -405537848 + m4) | 0;
  b = (c + ((t << 20) | (t >>> 12))) | 0;
  t = (a + ((d & b) | (~d & c)) + 568446438 + m9) | 0;
  a = (b + ((t << 5) | (t >>> 27))) | 0;
  t = (d + ((c & a) | (~c & b)) + -1019803690 + m14) | 0;
  d = (a + ((t << 9) | (t >>> 23))) | 0;
  t = (c + ((b & d) | (~b & a)) + -187363961 + m3) | 0;
  c = (d + ((t << 14) | (t >>> 18))) | 0;
  t = (b + ((a & c) | (~a & d)) + 1163531501 + m8) | 0;
  b = (c + ((t << 20) | (t >>> 12))) | 0;
  t = (a + ((d & b) | (~d & c)) + -1444681467 + m13) | 0;
  a = (b + ((t << 5) | (t >>> 27))) | 0;
  t = (d + ((c & a) | (~c & b)) + -51403784 + m2) | 0;
  d = (a + ((t << 9) | (t >>> 23))) | 0;
  t = (c + ((b & d) | (~b & a)) + 1735328473 + m7) | 0;
  c = (d + ((t << 14) | (t >>> 18))) | 0;
  t = (b + ((a & c) | (~a & d)) + -1926607734 + m12) | 0;
  b = (c + ((t << 20) | (t >>> 12))) | 0;
  t = (a + (b ^ c ^ d) + -378558 + m5) | 0;
  a = (b + ((t << 4) | (t >>> 28))) | 0;
  t = (d + (a ^ b ^ c) + -2022574463 + m8) | 0;
  d = (a + ((t << 11) | (t >>> 21))) | 0;
  t = (c + (d ^ a ^ b) + 1839030562 + m11) | 0;
  c = (d + ((t << 16) | (t >>> 16))) | 0;
  t = (b + (c ^ d ^ a) + -35309556 + m14) | 0;
  b = (c + ((t << 23) | (t >>> 9))) | 0;
  t = (a + (b ^ c ^ d) + -1530992060 + m1) | 0;
  a = (b + ((t << 4) | (t >>> 28))) | 0;
  t = (d + (a ^ b ^ c) + 1272893353 + m4) | 0;
  d = (a + ((t << 11) | (t >>> 21))) | 0;
  t = (c + (d ^ a ^ b) + -155497632 + m7) | 0;
  c = (d + ((t << 16) | (t >>> 16))) | 0;
  t = (b + (c ^ d ^ a) + -1094730640 + m10) | 0;
  b = (c + ((t << 23) | (t >>> 9))) | 0;
  t = (a + (b ^ c ^ d) + 681279174 + m13) | 0;
  a = (b + ((t << 4) | (t >>> 28))) | 0;
  t = (d + (a ^ b ^ c) + -358537222 + m0) | 0;
  d = (a + ((t << 11) | (t >>> 21))) | 0;
  t = (c + (d ^ a ^ b) + -722521979 + m3) | 0;
  c = (d + ((t << 16) | (t >>> 16))) | 0;
  t = (b + (c ^ d ^ a) + 76029189 + m6) | 0;
  b = (c + ((t << 23) | (t >>> 9))) | 0;
  t = (a + (b ^ c ^ d) + -640364487 + m9) | 0;
  a = (b + ((t << 4) | (t >>> 28))) | 0;
  t = (d + (a ^ b ^ c) + -421815835 + m12) | 0;
  d = (a + ((t << 11) | (t >>> 21))) | 0;
  t = (c + (d ^ a ^ b) + 530742520 + m15) | 0;
  c = (d + ((t << 16) | (t >>> 16))) | 0;
  t = (b + (c ^ d ^ a) + -995338651 + m2) | 0;
  b = (c + ((t << 23) | (t >>> 9))) | 0;
  t = (a + (c ^ (b | ~d)) + -198630844 + m0) | 0;
  a = (b + ((t << 6) | (t >>> 26))) | 0;
  t = (d + (b ^ (a | ~c)) + 1126891415 + m7) | 0;
  d = (a + ((t << 10) | (t >>> 22))) | 0;
  t = (c + (a ^ (d | ~b)) + -1416354905 + m14) | 0;
  c = (d + ((t << 15) | (t >>> 17))) | 0;
  t = (b + (d ^ (c | ~a)) + -57434055 + m5) | 0;
  b = (c + ((t << 21) | (t >>> 11))) | 0;
  t = (a + (c ^ (b | ~d)) + 1700485571 + m12) | 0;
  a = (b + ((t << 6) | (t >>> 26))) | 0;
  t = (d + (b ^ (a | ~c)) + -1894986606 + m3) | 0;
  d = (a + ((t << 10) | (t >>> 22))) | 0;
  t = (c + (a ^ (d | ~b)) + -1051523 + m10) | 0;
  c = (d + ((t << 15) | (t >>> 17))) | 0;
  t = (b + (d ^ (c | ~a)) + -2054922799 + m1) | 0;
  b = (c + ((t << 21) | (t >>> 11))) | 0;
  t = (a + (c ^ (b | ~d)) + 1873313359 + m8) | 0;
  a = (b + ((t << 6) | (t >>> 26))) | 0;
  t = (d + (b ^ (a | ~c)) + -30611744 + m15) | 0;
  d = (a + ((t << 10) | (t >>> 22))) | 0;
  t = (c + (a ^ (d | ~b)) + -1560198380 + m6) | 0;
  c = (d + ((t << 15) | (t >>> 17))) | 0;
  t = (b + (d ^ (c | ~a)) + 1309151649 + m13) | 0;
  b = (c + ((t << 21) | (t >>> 11))) | 0;
  t = (a + (c ^ (b | ~d)) + -145523070 + m4) | 0;
  a = (b + ((t << 6) | (t >>> 26))) | 0;
  t = (d + (b ^ (a | ~c)) + -1120210379 + m11) | 0;
  d = (a + ((t << 10) | (t >>> 22))) | 0;
  t = (c + (a ^ (d | ~b)) + 718787259 + m2) | 0;
  c = (d + ((t << 15) | (t >>> 17))) | 0;
  t = (b + (d ^ (c | ~a)) + -343485551 + m9) | 0;
  b = (c + ((t << 21) | (t >>> 11))) | 0;
  h0 = (h0 + a) | 0;
  h1 = (h1 + b) | 0;
  h2 = (h2 + c) | 0;
  h3 = (h3 + d) | 0;
}

function put(destination: Uint8Array, at: number, word: number): void {
  destination[at] = word & 0xff;
  destination[at + 1] = (word >>> 8) & 0xff;
  destination[at + 2] = (word >>> 16) & 0xff;
  destination[at + 3] = (word >>> 24) & 0xff;
}

/** Writes the 16-byte MD5 of `source` to `destination` (offset 0) and returns it. */
export function md5(source: Uint8Array, destination: Uint8Array = new Uint8Array(16)): Uint8Array {
  h0 = 0x67452301;
  h1 = 0xefcdab89 | 0;
  h2 = 0x98badcfe | 0;
  h3 = 0x10325476;
  const length = source.length;
  const full = length - (length % 64);
  for (let offset = 0; offset < full; offset += 64) block(source, offset);

  // The tail, the 0x80 marker and the bit length: one or two final blocks.
  TAIL.fill(0);
  const remaining = length - full;
  for (let i = 0; i < remaining; i++) TAIL[i] = source[full + i] as number;
  TAIL[remaining] = 0x80;
  const tailBytes = remaining < 56 ? 64 : 128;
  const bitsLow = (length * 8) >>> 0;
  const bitsHigh = Math.floor(length / 0x20000000) >>> 0;
  put(TAIL, tailBytes - 8, bitsLow);
  put(TAIL, tailBytes - 4, bitsHigh);
  block(TAIL, 0);
  if (tailBytes === 128) block(TAIL, 64);

  put(destination, 0, h0);
  put(destination, 4, h1);
  put(destination, 8, h2);
  put(destination, 12, h3);
  return destination;
}
