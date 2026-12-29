// How many rows a download will have brought (1.9.0). A plan's counts are upper bounds - they include rows a subscription's When filter
// leaves out - so a finished download said "229,237 of 308,124". Each part that ends puts what it carried in the place of its estimate.
// The C# twin: G9CDownloadTotal.cs.
export class DownloadTotal {
  private readonly _parts: readonly { readonly rows: number }[];
  /** For each part met in this download: the rows that were here when it began. */
  private readonly _begins: { [part: number]: number } = { 0: 0 };

  constructor(parts: readonly { readonly rows: number }[]) {
    this._parts = parts;
  }

  /** The total while part `part` is coming (every part before it has ended) and `rows` rows are here. Never less than `rows`. */
  at(part: number, rows: number): number {
    let begin = this._begins[part];
    if (begin === undefined) {
      // Met at its start, by a part that just ended - or in the middle, by a download resumed in a new life of the app: then the part's
      // share of `rows` is not known, and counting it as still to come only keeps the total high until the part ends.
      begin = this._begins[part] = rows;
    }
    let total = rows;
    for (let i = Math.max(0, part); i < this._parts.length; i++) {
      const planned = Math.max(0, (this._parts[i] as { rows: number }).rows);
      total += i === part ? Math.max(0, planned - Math.max(0, rows - begin)) : planned;
    }
    return total;
  }
}
