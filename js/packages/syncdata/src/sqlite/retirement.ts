// Retiring what the store keeps for tables and subscriptions the model no longer has (ADR-0088). The C# twin:
// G9CSqliteSyncStore.Retirement.cs, the same checks, statements, order and event ids (PARITY.md).
import { G9SyncErrorCodes } from '../abstractions/errors.js';
import { foreignTriggerNames } from './apply.js';
import { asNumber, asString, type G9SqliteConnection } from './connection.js';
import { meta, readPersistedDefinitions, readSubscriptions, type StoreInternals } from './internals.js';
import { quote, TID_TABLES, TRIGGER_KINDS, triggerBareName } from './sql.js';

/** `G9CSqliteRetirementOptions`. The defaults only REPORT: nothing changes until `apply` is true. */
export interface G9SqliteRetirementOptions {
  /** False (default): a dry run - every check runs, nothing changes, and the report says what would happen and why. */
  apply?: boolean;
  /** Local tables to consider. Omitted: every table the store registered that is not in its model. */
  tables?: readonly string[];
  /** Also drop the local table itself, with its rows. Off by default: the app may still read the data. Never for a kept table. */
  dropLocalTables?: boolean;
  /**
   * Remove subscriptions the server no longer defines: the last Hello did not define the name AND the server answered
   * `G9S-SUB-UNKNOWN` for it. Their rows stay where they are (Keep). Default true.
   */
  removeUnknownSubscriptions?: boolean;
}

/** `G9ESqliteRetirementOutcome`. */
export const G9ESqliteRetirementOutcome = {
  WouldRetire: 0,
  Retired: 1,
  KeptPendingChanges: 2,
  SkippedInModel: 3,
  NotRegistered: 4,
} as const;
export type G9ESqliteRetirementOutcome = (typeof G9ESqliteRetirementOutcome)[keyof typeof G9ESqliteRetirementOutcome];

const OUTCOME_NAMES = ['WouldRetire', 'Retired', 'KeptPendingChanges', 'SkippedInModel', 'NotRegistered'];

/** `G9CSqliteRetiredTable`. */
export interface G9SqliteRetiredTable {
  localName: string;
  /** The store's id of the table; 0 when there is none. */
  tid: number;
  outcome: G9ESqliteRetirementOutcome;
  reason: string;
  trackedRows: number;
  dirtyRows: number;
  rejectedRows: number;
  pendingCommandRows: number;
  quarantinedRows: number;
  /** The library's triggers on it (dropped, or that would be). */
  triggers: string[];
  localTableExists: boolean;
  localTableDropped: boolean;
}

/** `G9CSqliteRetiredSubscription`. */
export interface G9SqliteRetiredSubscription {
  key: string;
  name: string;
  /** WouldRetire or Retired (removed). */
  outcome: G9ESqliteRetirementOutcome;
  reason: string;
}

/** `G9CSqliteRetirementResult`. */
export interface G9SqliteRetirementResult {
  /** False for a dry run. */
  applied: boolean;
  tables: G9SqliteRetiredTable[];
  subscriptions: G9SqliteRetiredSubscription[];
  /** Triggers the library does not recognise, before. Any one keeps downloads on the slow path (ADR-0034). */
  foreignTriggersBefore: string[];
  /** The same, after (a dry run: what would remain). */
  foreignTriggersAfter: string[];
}

/** The report as text, one line per table and subscription - for a log or a review (`Describe()`). */
export function describeRetirement(result: G9SqliteRetirementResult): string {
  let text =
    (result.applied ? 'G9SyncData device retirement' : 'G9SyncData device retirement (dry run)') +
    `: ${result.tables.length} table(s), ${result.subscriptions.length} subscription(s); foreign triggers ${result.foreignTriggersBefore.length} -> ${result.foreignTriggersAfter.length}\n`;
  for (const table of result.tables) text += `- table ${table.localName}: ${OUTCOME_NAMES[table.outcome]} - ${table.reason}\n`;
  for (const subscription of result.subscriptions) text += `- subscription ${subscription.key}: ${OUTCOME_NAMES[subscription.outcome]} - ${subscription.reason}\n`;
  return text;
}

const UNKNOWN_REASON = 'the server no longer defines it (G9S-SUB-UNKNOWN); its rows are kept';

/**
 * The store's `retireOutsideModel` (ADR-0088). `removeKeep` is the store's own subscription removal with the Keep policy (its own lock and
 * transaction), called after the tables, outside the write lock.
 */
export async function retireOutsideModel(
  store: StoreInternals,
  options: G9SqliteRetirementOptions,
  removeKeep: (key: string) => Promise<void>,
): Promise<G9SqliteRetirementResult> {
  store.ensureInitialized();
  const apply = options.apply === true;
  const result: G9SqliteRetirementResult = { applied: apply, tables: [], subscriptions: [], foreignTriggersBefore: [], foreignTriggersAfter: [] };
  const unknown: { key: string; name: string }[] = [];

  await store.writeLock.run(async () => {
    const connection = store.writer();
    result.foreignTriggersBefore.push(...(await foreignTriggerNames(store, connection)));
    const registered = (await connection.query('SELECT tid, local_name FROM g9_tables ORDER BY tid')).map((r) => ({ tid: asNumber(r[0]), localName: asString(r[1]) }));

    const wanted = options.tables === undefined ? null : new Set(options.tables.map((n) => n.toLowerCase()));
    if (options.tables !== undefined) {
      const names = Array.from(new Map(options.tables.map((n) => [n.toLowerCase(), n] as [string, string])).values()).sort(ordinalIgnoreCase);
      for (const name of names) {
        if (store.byLocal.has(name.toLowerCase())) {
          result.tables.push(skipped(name, G9ESqliteRetirementOutcome.SkippedInModel, "the table is in the store's model", true));
        } else if (!registered.some((r) => r.localName.toLowerCase() === name.toLowerCase())) {
          result.tables.push(skipped(name, G9ESqliteRetirementOutcome.NotRegistered, 'the store has no record of this table', false));
        }
      }
    }

    for (const { tid, localName } of registered) {
      if (store.byLocal.has(localName.toLowerCase()) || (wanted !== null && !wanted.has(localName.toLowerCase()))) continue;
      const entry = await retireTable(connection, tid, localName, options);
      result.tables.push(entry);
      if (!apply) store.log('information', 20128, `G9SyncData retirement dry run: table ${entry.localName}: ${OUTCOME_NAMES[entry.outcome]} - ${entry.reason}`);
      else if (entry.outcome === G9ESqliteRetirementOutcome.Retired) {
        store.log(
          'information',
          20125,
          `G9SyncData retired table ${entry.localName} (tid ${entry.tid}) outside the model: ${entry.trackedRows} tracked row record(s) and ${entry.triggers.length} trigger(s) removed, local table dropped: ${entry.localTableDropped ? 'True' : 'False'}`,
        );
      } else store.log('warning', 20126, `G9SyncData kept table ${entry.localName} (tid ${entry.tid}) outside the model: ${entry.reason}`);
    }

    const json = options.removeUnknownSubscriptions === false ? null : await meta(connection, 'definitions_json');
    if (json !== null) {
      const defined = new Set(readPersistedDefinitions(json).map((d) => d.name));
      for (const s of await readSubscriptions(connection, null)) {
        if (s.lastErrorCode === G9SyncErrorCodes.UnknownSubscription && !defined.has(s.name)) unknown.push({ key: s.key, name: s.name });
      }
    }

    if (!apply) {
      const going = new Set(result.tables.filter((t) => t.outcome === G9ESqliteRetirementOutcome.WouldRetire).flatMap((t) => t.triggers.map((n) => n.toLowerCase())));
      result.foreignTriggersAfter.push(...result.foreignTriggersBefore.filter((t) => !going.has(t.toLowerCase())));
    }
  });

  for (const { key, name } of unknown) {
    if (apply) await removeKeep(key);
    const outcome = apply ? G9ESqliteRetirementOutcome.Retired : G9ESqliteRetirementOutcome.WouldRetire;
    result.subscriptions.push({ key, name, outcome, reason: UNKNOWN_REASON });
    if (apply) store.log('information', 20127, `G9SyncData removed subscription ${key}: the server no longer defines it (G9S-SUB-UNKNOWN); its rows are kept`);
    else store.log('information', 20128, `G9SyncData retirement dry run: subscription ${key}: ${OUTCOME_NAMES[outcome]} - ${UNKNOWN_REASON}`);
  }

  if (apply) result.foreignTriggersAfter.push(...(await foreignTriggerNames(store, store.reader())));
  return result;
}

async function retireTable(connection: G9SqliteConnection, tid: number, localName: string, options: G9SqliteRetirementOptions): Promise<G9SqliteRetiredTable> {
  const apply = options.apply === true;
  // Counted inside the transaction that acts on them: an immediate one takes SQLite's write lock, so an app write through a leftover
  // trigger cannot add a pending change between the count and the deletes.
  return connection.transaction(apply ? 'immediate' : 'deferred', async () => {
    const [counts] = await connection.query(
      'SELECT (SELECT count(*) FROM g9_rows WHERE tid = $t), (SELECT count(*) FROM g9_rows WHERE tid = $t AND dirty <> 0), ' +
        '(SELECT count(*) FROM (SELECT pk FROM g9_rows WHERE tid = $t AND rejected <> 0 UNION SELECT pk FROM g9_rejections WHERE tid = $t)), ' +
        '(SELECT count(*) FROM g9_command_rows AS r JOIN g9_commands AS c ON c.command_id = r.command_id WHERE r.tid = $t AND c.state = 0), ' +
        '(SELECT count(*) FROM g9_quarantine WHERE tid = $t), ' +
        "(SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $n COLLATE NOCASE)",
      { $t: tid, $n: localName },
    );
    const [tracked, dirty, rejected, commands, quarantined, existsCount] = (counts ?? []).map((v) => asNumber(v));
    const exists = (existsCount ?? 0) > 0;
    const present = new Set((await connection.query("SELECT lower(name) FROM sqlite_master WHERE type = 'trigger'")).map((r) => asString(r[0])));
    const triggers = TRIGGER_KINDS.map((kind) => triggerBareName(localName, kind)).filter((name) => present.has(name.toLowerCase()));
    const base = { localName, tid, trackedRows: tracked ?? 0, triggers, localTableExists: exists };

    if ((dirty ?? 0) + (rejected ?? 0) + (commands ?? 0) + (quarantined ?? 0) > 0) {
      return {
        ...base,
        outcome: G9ESqliteRetirementOutcome.KeptPendingChanges,
        dirtyRows: dirty ?? 0,
        rejectedRows: rejected ?? 0,
        pendingCommandRows: commands ?? 0,
        quarantinedRows: quarantined ?? 0,
        localTableDropped: false,
        reason:
          `it holds ${dirty} pending change(s), ${rejected} rejection(s), ${commands} queued command row(s) and ${quarantined} quarantined row(s); ` +
          'everything is kept - export or resolve them first',
      };
    }

    const drop = options.dropLocalTables === true && exists;
    if (apply) {
      for (const trigger of triggers) await connection.exec('DROP TRIGGER IF EXISTS ' + quote(trigger));
      for (const table of TID_TABLES) await connection.exec(`DELETE FROM ${table} WHERE tid = $t`, { $t: tid });
      await connection.exec('DELETE FROM g9_tables WHERE tid = $t', { $t: tid });
      if (drop) await connection.exec('DROP TABLE ' + quote(localName));
    }
    return {
      ...base,
      outcome: apply ? G9ESqliteRetirementOutcome.Retired : G9ESqliteRetirementOutcome.WouldRetire,
      dirtyRows: 0,
      rejectedRows: 0,
      pendingCommandRows: 0,
      quarantinedRows: 0,
      localTableDropped: apply && drop,
      reason: !exists
        ? 'outside the model, nothing pending; the local table no longer exists'
        : drop
          ? 'outside the model, nothing pending; the local table and its rows are dropped (DropLocalTables)'
          : 'outside the model, nothing pending; the local table keeps its rows',
    };
  });
}

function skipped(localName: string, outcome: G9ESqliteRetirementOutcome, reason: string, exists: boolean): G9SqliteRetiredTable {
  return {
    localName,
    tid: 0,
    outcome,
    reason,
    trackedRows: 0,
    dirtyRows: 0,
    rejectedRows: 0,
    pendingCommandRows: 0,
    quarantinedRows: 0,
    triggers: [],
    localTableExists: exists,
    localTableDropped: false,
  };
}

function ordinalIgnoreCase(a: string, b: string): number {
  const x = a.toUpperCase();
  const y = b.toUpperCase();
  return x < y ? -1 : x > y ? 1 : 0;
}
