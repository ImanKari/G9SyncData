// Twins of G9SyncData.Protocol/Dtos/*.cs. Property names are the camelCase of the .NET names (the JSON wire names);
// the MessagePack codec maps them to the PascalCase keys Nerdbank.MessagePack writes. .NET `long` values are numbers
// except where they must stay exact: reconciliation digests and conflict masks are G9Long.
import type { G9EConflictPolicy, G9EMoveOutPolicy, G9ESyncColumnType, G9ESyncDirection } from '../abstractions/enums.js';
import { G9SyncException } from '../abstractions/errors.js';
import type { G9Long } from '../abstractions/long.js';

/** What a subscription must do next, as decided by the server (`G9ESubscriptionAction`). */
export const G9ESubscriptionAction = {
  Ok: 0,
  Initial: 1,
  Reconcile: 2,
  ResyncRequired: 3,
  Unknown: 4,
  InvalidParameters: 5,
  Forbidden: 6,
} as const;
export type G9ESubscriptionAction = (typeof G9ESubscriptionAction)[keyof typeof G9ESubscriptionAction];

/** Kind of a planned pull part (`G9EPullPartKind`). */
export const G9EPullPartKind = {
  Snapshot: 0,
  Delta: 1,
  Backfill: 2,
  /** A subscription's snapshot as a SQLite file (ADR-0072), streamed as file segments (`G9DtSyncChunk.file`). */
  SnapshotFile: 3,
} as const;
export type G9EPullPartKind = (typeof G9EPullPartKind)[keyof typeof G9EPullPartKind];

/** Outcome of a command executed by the server (`G9ECommandStatus`). */
export const G9ECommandStatus = {
  Ok: 0,
  Rejected: 1,
  Superseded: 2,
} as const;
export type G9ECommandStatus = (typeof G9ECommandStatus)[keyof typeof G9ECommandStatus];

// ---------------------------------------------------------------- common

export interface G9DtSyncError {
  code: string;
  message: string;
  retryable: boolean;
  details?: string | null;
}

/** `G9DtSyncError.ToException()`. */
export function syncErrorToException(error: G9DtSyncError): G9SyncException {
  return new G9SyncException(error.code, error.message, { retryable: error.retryable, details: error.details ?? null });
}

/** `G9DtSyncError.From(exception)`. */
export function syncErrorFrom(exception: G9SyncException): G9DtSyncError {
  return { code: exception.code, message: exception.message, retryable: exception.retryable, details: exception.details };
}

export interface G9DtColumnModel {
  name: string;
  type: G9ESyncColumnType;
  nullable: boolean;
}

/** A subscription as the client holds it: name, canonical parameters and its sync state. */
export interface G9DtSubscriptionRef {
  name: string;
  parameters: { [name: string]: string };
  /** Opaque server cursor of the last completed pull. Null before the first pull. */
  cursor?: string | null;
  definitionHash?: string | null;
  authHash?: string | null;
}

/** Resume point after a chunk. Only chunks that carry one are safe restart points. */
export interface G9DtPullContinuation {
  partIndex: number;
  afterKey?: string | null;
  nextSequence: number;
  /** Asked by the client with a pull: the most payload bytes one message of a snapshot file may carry (1.7.0, ADR-0111); absent = whole segments. */
  fileMessageBytes?: number;
  /**
   * What the client still holds of the segment the pull starts at (1.8.0, ADR-0112): `<file sha256>:<segment>:<compressed bytes>`. The
   * server sends that segment from there on ({@link G9DtFileSegment.at}), or from its start when it is not that file.
   */
  fileHeld?: string | null;
}

/** One unit of a data stream; `payload` is a G9RowBatch frame. */
export interface G9DtSyncChunk {
  sequence: number;
  payload?: Uint8Array | null;
  rowCount: number;
  subscriptionKey?: string | null;
  isFinal: boolean;
  continuation?: G9DtPullContinuation | null;
  reconcileSummary?: G9DtReconcileSummary | null;
  /** Set when the chunk carries a snapshot-file segment (ADR-0072): `payload` is then the segment, Brotli-compressed on its own. */
  file?: G9DtFileSegment | null;
}

/** Server → client hint that tables changed. */
export interface G9DtChangesAvailable {
  tables: string[];
}

// ---------------------------------------------------------------- hello

export interface G9DtClientTableModel {
  name: string;
  keyColumn: string;
  keyType: G9ESyncColumnType;
  columns: G9DtColumnModel[];
}

export interface G9DtHelloRequest {
  clientId: string;
  appVersion?: string | null;
  protocolVersion: number;
  tables: G9DtClientTableModel[];
  subscriptions: G9DtSubscriptionRef[];
  /** Instead of `tables` (sent empty): the server's id of the same model, given earlier on THIS connection (1.5.21). */
  modelHash?: string | null;
  /** The `tablesHash` of the negotiated tables the client holds: the same on the server → `tablesUnchanged` (1.5.21). */
  knownTablesHash?: string | null;
  /** The `definitionsHash` of the definitions the client holds: the same on the server → `definitionsUnchanged` (1.5.21). */
  knownDefinitionsHash?: string | null;
}

export interface G9DtColumnTypeMismatch {
  name: string;
  clientType: G9ESyncColumnType;
  serverType: G9ESyncColumnType;
}

/** The column set both sides agreed on for one table. */
export interface G9DtNegotiatedTable {
  tableId: number;
  name: string;
  keyColumn: string;
  keyType: G9ESyncColumnType;
  columns: G9DtColumnModel[];
  computedColumns: string[];
  readOnlyColumns: string[];
  /** Negotiated, writable columns the server merges (ADR-0082). Absent from an older server - then nothing is kept or sent. */
  mergeColumns?: string[];
  missingColumns: string[];
  typeMismatchColumns: G9DtColumnTypeMismatch[];
  direction: G9ESyncDirection;
  conflictPolicy: G9EConflictPolicy;
}

export interface G9DtParameterDefinition {
  name: string;
  type: G9ESyncColumnType;
  required: boolean;
  isList: boolean;
}

export interface G9DtSubscriptionDependency {
  name: string;
  required: boolean;
}

export interface G9DtSubscriptionDefinition {
  name: string;
  parameters: G9DtParameterDefinition[];
  dependsOn: G9DtSubscriptionDependency[];
  tables: string[];
  ephemeral: boolean;
  ttlSeconds: number;
  heavy: boolean;
  moveOutPolicy: G9EMoveOutPolicy;
  reconcileIntervalMinutes: number;
  definitionHash: string;
}

export interface G9DtSubscriptionState {
  key: string;
  action: G9ESubscriptionAction;
  definitionHash?: string | null;
  authHash?: string | null;
  message?: string | null;
}

export interface G9DtHelloResult {
  epoch: string;
  /** Server clock at the answer, epoch milliseconds UTC (.NET `DateTime ServerTimeUtc`). */
  serverTimeUtcMs: number;
  protocolVersion: number;
  tables: G9DtNegotiatedTable[];
  unknownTables: string[];
  definitions: G9DtSubscriptionDefinition[];
  subscriptions: G9DtSubscriptionState[];
  maxPushRows: number;
  maxPushBytes: number;
  /** The most keys the server accepts in one FetchRows request (ADR-0083); 0 from an older server, whose default was 10,000. */
  maxFetchKeys?: number;
  error?: G9DtSyncError | null;
  /** The server's id of the client model this Hello was negotiated from (1.5.21); null from an older server. */
  modelHash?: string | null;
  /** The request named a model the server no longer holds: send the Hello again WITH the tables (1.5.21). */
  modelRequired?: boolean;
  tablesHash?: string | null;
  /** `tables` and `unknownTables` were left out: the client holds them (1.5.21). */
  tablesUnchanged?: boolean;
  definitionsHash?: string | null;
  /** `definitions` was left out: the client holds it (1.5.21). */
  definitionsUnchanged?: boolean;
}

// ---------------------------------------------------------------- push / pull

export interface G9DtTableColumns {
  tableId: number;
  columns: string[];
  /**
   * Push only (ADR-0082): the merge columns whose BASE values ride in this table's `Upsert` sections of the push frames, in that section's
   * column order (key, presence mask in the version field, one String per column). Absent from older clients.
   */
  mergeColumns?: string[];
}

export interface G9DtRowRef {
  tableId: number;
  key: string;
}

export interface G9DtCommand {
  commandId: string;
  sequence: number;
  name: string;
  version: number;
  payload: string;
  createdUtcMs: number;
  touched: G9DtRowRef[];
}

export interface G9DtCommandResult {
  commandId: string;
  status: G9ECommandStatus;
  code?: string | null;
  message?: string | null;
  result?: string | null;
}

export interface G9DtPushRequest {
  clientId: string;
  batchId: number;
  subscriptions: G9DtSubscriptionRef[];
  tables: G9DtTableColumns[];
  commands: G9DtCommand[];
  heldTables: G9DtTableColumns[];
  frameVersion: number;
}

export interface G9DtAcceptedRows {
  tableId: number;
  keys: string[];
  versions: number[];
  deleted: boolean[];
}

export interface G9DtRowRejection {
  tableId: number;
  key: string;
  code: string;
  message?: string | null;
  sqlState?: string | null;
  constraint?: string | null;
  column?: string | null;
  details?: string | null;
}

export interface G9DtRowConflict {
  tableId: number;
  key: string;
  code: string;
  /** Bits (push column order) the server changed after the client's base version; -1 when unknown. */
  serverChangedMask: G9Long;
  partiallyApplied: boolean;
}

export interface G9DtPushResult {
  batchId: number;
  alreadyApplied: boolean;
  accepted: G9DtAcceptedRows[];
  rejections: G9DtRowRejection[];
  conflicts: G9DtRowConflict[];
  canonicalFrames: Uint8Array[];
  commandResults: G9DtCommandResult[];
  error?: G9DtSyncError | null;
}

export interface G9DtBackfillRequest {
  tableId: number;
  columns: string[];
}

export interface G9DtPullRequest {
  clientId: string;
  subscriptions: G9DtSubscriptionRef[];
  tables: G9DtTableColumns[];
  backfills: G9DtBackfillRequest[];
  frameVersion: number;
  /** Set when the client accepts large first downloads as SQLite snapshot files (ADR-0072); absent = rows only. */
  snapshotFiles?: G9DtSnapshotFileRequest | null;
}

export interface G9DtPlannedPart {
  subscriptionKey: string;
  /** 0 for a snapshot-file part, whose tables are in `file`. */
  tableId: number;
  kind: G9EPullPartKind;
  rows: number;
  estimatedBytes: number;
  /** The file a snapshot-file part delivers; null for every other kind. */
  file?: G9DtPlannedFile | null;
}

// ---------------------------------------------------------------- snapshot files (ADR-0072)

/** The client's offer to receive snapshot files: its storage forms and the shape of every table it receives. */
export interface G9DtSnapshotFileRequest {
  formatVersion: number;
  storage: G9DtSnapshotFileStorage;
  tables: G9DtSnapshotFileTable[];
  minRows: number;
  maxBytes: number;
  maxFiles: number;
}

export interface G9DtSnapshotFileStorage {
  dateTimeAsTicks: boolean;
  dateTimeFormat: string;
  decimalAsText: boolean;
}

/** One device table: local name, key and synced columns in LOCAL order, declared indexes. */
export interface G9DtSnapshotFileTable {
  tableId: number;
  localName: string;
  keyColumn: string;
  keyType: G9ESyncColumnType;
  columns: G9DtColumnModel[];
  indexes: G9DtSnapshotFileIndex[];
}

export interface G9DtSnapshotFileIndex {
  name: string;
  columns: string[];
  unique: boolean;
}

export interface G9DtPlannedFile {
  fileId: string;
  /** When the server's state the file holds was taken (epoch ms UTC; .NET `DateTime SnapshotUtc`). */
  snapshotUtcMs: number;
  tables: G9DtPlannedFileTable[];
}

export interface G9DtPlannedFileTable {
  tableId: number;
  rows: number;
}

/** One segment of a snapshot file: `length` raw bytes at `offset`, compressed on its own. */
export interface G9DtFileSegment {
  fileId: string;
  index: number;
  offset: number;
  length: number;
  /** SHA-256 of the raw segment, lower-case hex. */
  sha256: string;
  /** Set on the first segment a stream sends for the file (also after a resume). */
  manifest?: G9DtSnapshotFileManifest | null;
  /** Which of `parts` consecutive messages of this segment the chunk is (1.7.0, ADR-0111); only for a client that asked. */
  part?: number;
  /** How many messages the segment comes in; 0, 1 or absent = the payload is the whole segment. */
  parts?: number;
  /** Where in the compressed segment the first of these messages starts (1.8.0, ADR-0112): what the client said it holds. */
  at?: number;
}

export interface G9DtSnapshotFileManifest {
  fileId: string;
  formatVersion: number;
  bytes: number;
  segmentBytes: number;
  segments: number;
  sha256: string;
  compression: string;
  /** Epoch ms UTC (.NET `DateTime BuiltUtc`). */
  builtUtcMs: number;
  tables: G9DtSnapshotFileTableInfo[];
}

export interface G9DtSnapshotFileTableInfo {
  tableId: number;
  name: string;
  versionTable: string;
  rows: number;
}

export interface G9DtSubscriptionCursor {
  key: string;
  cursor: string;
  definitionHash: string;
  authHash: string;
}

export interface G9DtPullPlan {
  token: string;
  parts: G9DtPlannedPart[];
  totalRows: number;
  estimatedBytes: number;
  cursors: G9DtSubscriptionCursor[];
  skipped: G9DtSubscriptionState[];
  error?: G9DtSyncError | null;
}

export interface G9DtTableDigest {
  tableId: number;
  computedColumns: string[];
  /** 256 bucket digests (XOR of row hashes). */
  digests: G9Long[];
  /** 256 bucket row counts. */
  counts: number[];
  /**
   * The sampled buckets (ADR-0083, `G9SyncDigest.SampleBuckets`) whose 256 second-level cells follow in sampleDigests /
   * sampleCounts, bucket by bucket - the server's estimate of how many rows really differ. Empty for a small table.
   */
  sampleBuckets?: number[];
  /** 256 cell digests per sampled bucket. */
  sampleDigests?: G9Long[];
  /** 256 cell row counts per sampled bucket. */
  sampleCounts?: number[];
}

export interface G9DtReconcileRequest {
  clientId: string;
  subscription: G9DtSubscriptionRef;
  tables: G9DtTableDigest[];
  frameVersion: number;
  /** The client takes a hand-over to a snapshot pull (ADR-0083); false from older clients. */
  handOver?: boolean;
}

/** The server's view of one table's difference (ADR-0083). */
export interface G9DtTableDifference {
  tableId: number;
  /** Rows of the table in the subscription: the larger of the server's and the device's count. */
  rows: number;
  /** Estimated rows that differ. */
  differing: number;
  /** Buckets that differ. */
  buckets: number;
}

export interface G9DtTableBuckets {
  tableId: number;
  buckets: number[];
}

export interface G9DtReconcileSummary {
  cursor: string;
  definitionHash: string;
  authHash: string;
  mismatched: G9DtTableBuckets[];
  /** The server judged the difference a download (ADR-0083): it listed no keys; the client clears the cursor. */
  handOver: boolean;
  /** The server's estimate per table that differs (ADR-0083); empty from older servers. */
  differences: G9DtTableDifference[];
  /**
   * Where the server's part went (1.5.31, ADR-0089), all 0 from older servers: from the call's arrival until its store started
   * (authorisation, the subscription, the wait for a pull slot) ...
   */
  startMs: number;
  /** ... until every table's digest was known (connection, snapshot, digest cache proofs, digest queries) ... */
  digestMs: number;
  /** ... and the key listing with its stream after that. */
  listingMs: number;
  /** Tables whose digest the server's digest cache answered (ADR-0024). */
  cachedTables: number;
}

export interface G9DtFetchRowsRequest {
  clientId: string;
  subscription: G9DtSubscriptionRef;
  tableId: number;
  keys: string[];
  columns: string[];
  frameVersion: number;
}
