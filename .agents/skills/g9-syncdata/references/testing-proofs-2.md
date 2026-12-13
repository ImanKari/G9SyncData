# What the integration tests prove: writes and later suites

The second half of the requirement map (the first: `testing-proofs.md`).

## Writes, EF Core, commands, revocation and later suites

| Class / test | Requirement |
|---|---|
| **G9SyncData.Tests / Server/EfCoreModelExtractorTests** (LES-0034 additions) | owned JSON document = one text column cast to `jsonb`; owned/complex types split into the table contribute columns with the table's nullability; exclusion/read-only by member path; the EF writer demands a converter for a writable JSON document |
| **Writes/RequiredColumnTests** (LES-0034, LES-0035) | |
| `A_required_column_uploads_cannot_fill_stops_the_server_at_startup` | NOT NULL, no default, not writable, no writer → `G9S-MODEL-INVALID` |
| `A_row_writer_that_supplies_a_required_column_owns_the_check_and_the_value` | a writer takes over the check and fills the column |
| `Rows_a_writer_returns_carry_every_column_the_device_holds_including_server_owned_ones` | canonical rows in the device's columns (`HeldTables`) |
| `An_insert_through_EF_Core_saves_the_owned_json_document_its_constructor_created` | `db.Add` tracks owned JSON (failed with `State = Added`) |
| **Writes/EfCoreRowWriterTests** (ADR-0025 rows) | |
| `Uploads_go_through_SaveChanges_so_the_application_stamps_them_and_the_device_receives_the_stamped_row` | interceptor runs; canonical rows |
| `A_row_the_application_rejects_is_isolated_while_the_others_are_written` | `G9CRowRejectedException` + bisection |
| `A_database_error_inside_SaveChanges_is_isolated_with_its_real_sqlstate` | DbUpdateException unwrapped to 23505 |
| `Only_the_columns_the_policy_applies_are_written_so_a_concurrent_server_edit_survives` | apply mask honoured by the writer |
| `Deletes_go_through_the_context` | deletes seen by the interceptor |
| `A_writer_for_an_entity_that_maps_to_no_synced_table_stops_the_server_at_startup` | no silent no-op writers |
| **Writes/CommandTests** (ADR-0025 commands) | |
| `A_swap_that_row_writes_cannot_express_succeeds_as_a_command_and_both_sides_agree` | E-09 class: rows collide (23505), the command succeeds; EF handler |
| `A_rejected_command_keeps_nothing_on_the_server_and_restores_the_device` | savepoint rollback of a partial write; device reverts |
| `A_command_whose_result_was_lost_is_executed_once` | replayed batch |
| `A_command_resent_in_a_new_batch_after_its_result_was_lost_returns_the_stored_outcome_without_running_again` | command log idempotency |
| `A_pending_command_survives_an_app_restart_and_runs_on_the_next_sync` | durable outbox |
| `A_pull_does_not_overwrite_a_row_its_pending_command_touched_and_the_result_settles_it` | protection + settle |
| `An_unknown_command_is_rejected_with_a_stable_code_and_the_device_is_restored` | `G9S-CMD-UNKNOWN` |
| `A_row_a_command_creates_outside_the_device_scope_is_not_kept_on_the_device` | visibility of canonical rows |
| `A_command_recorded_on_the_apps_own_connection_commits_with_the_apps_other_writes` | A-11: a raw app handle in its own transaction; invisible until the app commits; effects are not row changes |
| `A_command_on_the_apps_connection_is_undone_by_the_apps_rollback_and_by_its_own_failure` | savepoint rollback, app transaction survives, `BEGIN IMMEDIATE` path, `g9_ctx` reset |
| `A_connection_open_on_another_database_is_refused` | no silently lost command |
| **G9SyncData.Tests / Client/SqliteNativeTests** (ADR-0032) | lazy statement compilation; reader finishes the command; rebinding and change counts; value round trips; missing parameter; error codes; `BEGIN IMMEDIATE` lock; pooled handle rollback; `ClearPool` with a handle in use; borrowed handles; nested transactions; rejected connection strings; trigger execution switched per connection (prepared statements recompile), a handle returned with triggers off never reused, never switched on a borrowed handle |
| **G9SyncData.Tests / Client/SqliteBulkApplyTests** (ADR-0034) | plain indexes rebuilt byte-for-byte (partial, descending, app-created) and unique ones untouched; no rebuild for a non-empty table or below the threshold; a failed large apply rolls back rows AND dropped indexes and can be applied again; a unique duplicate still fails; every pooled handle afterwards has triggers on and `synchronous=FULL`; command triggers and capture still work; an app trigger keeps execution on and fires once per downloaded row; all fast paths off give the same result. Mutation-checked: removing the restores fails 4 tests |

| **Conflicts/ConflictRuleTests** (ADR-0031) | |
| `An_edit_of_a_row_the_server_deleted_is_rejected_by_rule_with_the_application_code` | `ServerDeleted` → `Reject` |
| `A_status_only_edit_newer_than_the_server_change_takes_the_device_value` | `ChangedOnly` + `ClientIsNewer` → `TakeClient` |
| `When_both_sides_change_the_note_the_device_keeps_it_and_the_server_keeps_its_other_columns` | `Overlapping` → `ApplyColumns`, partial conflict reported |
| `Disjoint_edits_merge` | `Disjoint` → `MergeColumns` |
| `A_rule_can_decide_by_looking_up_other_data_in_the_push_transaction` | `WhenAsync` querying another table |
| `A_conflict_no_rule_matches_falls_back_to_the_table_policy` | fallback |
| `Rules_and_the_Custom_policy_cannot_be_combined` | model validation |

| **Conflicts/KeptConflictTests** (LES-0072, `KeepLostConflicts`) | |
| `A_column_merge_keeps_the_overlapping_column_on_the_device_and_applies_the_rest` | only the lost column kept, the server's other change applied; code, column and server value on the rejection; retry wins |
| `Server_wins_keeps_the_whole_change_and_taking_the_server_copy_brings_it_back` | `G9S-CON-SERVER-WINS` kept; revert → `NeedsReconcile` → the server's value |
| `An_edit_of_a_row_the_server_deleted_stays_on_the_device` | `G9S-CON-DELETED`: the row is re-inserted; revert removes it |
| `A_delete_of_a_row_the_server_changed_stays_deleted_on_the_device_until_the_operator_decides` | a device delete is kept; retry deletes on the server |
| `Disjoint_edits_are_not_a_kept_conflict` | no loss, no rejection |

| **Revocation/RevocationPolicyTests** (ADR-0026) | |
| `Revoked_rows_without_pending_changes_are_deleted_and_counted` | default strict removal |
| `A_revoked_row_with_an_unsynchronised_edit_is_quarantined_and_can_be_restored_when_access_returns` | offline edit + revocation; quarantine; restore uploads only the user's columns |
| `A_policy_can_keep_revoked_rows_marked_and_say_why_until_they_are_visible_again` | MarkRevoked, rule/reason, unmarking |
| `RetainWhile_keeps_revoked_rows_until_its_condition_is_released` | re-evaluation at the end of runs |
| `A_custom_rule_can_redact_the_row_it_keeps` | editor; redaction never uploaded |
| `Unsubscribing_applies_the_policy_with_the_unsubscribed_reason` | unsubscribe path |
| **G9SyncData.Tests / Client/RevocationPolicyUnitTests** | defaults, first match, unique names |
| **Revocation/UnclaimedRowsTests** (1.5.19, LES-0090) | |
| `Only_adopted_rows_no_subscription_claimed_are_released_and_every_other_state_is_left_alone` | adopted + unclaimed → deleted; uploaded-unclaimed (`server_ver > 0`), pending change, rejected, revoked, ephemeral member, pending command, held rows kept; changed keys; tombstones in the change feed; nothing pending; idempotent |
| `A_pending_change_is_quarantined_only_when_asked_for_and_never_uploaded` | `includePending` with keys: quarantined with reason `Unclaimed` and its values; only the given keys; nothing reaches the server |
| `The_set_path_leaves_the_state_the_row_by_row_walk_leaves_and_releases_200000_rows_in_seconds` | set disposal = row-by-row walk on 20,000 rows (every `g9_rows` column, tombstone order); 200,000 rows in seconds (output: timings) |
| **Revocation/RefetchRowsTests** (1.5.19) | `A_column_the_server_starts_serving_empty_reaches_a_device_only_after_its_rows_are_fetched_again`: a forced reconcile keeps the old values (versions unchanged); `RefetchRowsAsync` marks only clean held rows; the next sync replaces them; a pending edit is kept and uploads |
| **FreshDatabaseFirstSyncTests** (after 1.5.31, LES-0100) | a fresh database's first sync, rows or snapshot file, is one plan, no reconcile, no fetch, `Downloaded` = rows + 1; `AdoptExistingRows` on it costs 2 reconciles and a fetch, rows still once; `RefetchRowsAsync` marks 0 before the download and all after it, and the next run downloads them again. Twin: `js/packages/syncdata/test/interop/freshDatabase.test.ts` |
| **WhenFilterColumnTests** (1.5.19) | a When filter on an unsynced column is reported at model validation; synced columns and the key are accepted |

| **Resync/EpochAndRestoreTests** | |
| `Reinstalling_capture_changes_the_epoch_and_devices_reconcile_to_the_rows_including_changes_made_without_capture` | epoch → `ResyncRequired` → reconcile; WAL rescan |
| `A_restored_backup_rotates_the_epoch_and_devices_converge_on_the_restored_rows_keeping_their_unsynced_edits` | database OID changed → epoch rotated, key sets purged; unsynced device edits survive |
| `A_copied_database_rotates_its_epoch_once_and_keeps_it_across_restarts` | `CREATE DATABASE … TEMPLATE` copy; rotation is not repeated |
| `A_cursor_newer_than_the_database_is_never_trusted` | point-in-time restore / failover: `pg_snapshot_xmax(cursor)` ahead of the database |
| **Resilience/SignalRConnectionLossTests** | |
| `A_pull_cut_mid_stream_reconnects_and_resumes_from_its_continuation` | real SignalR connection aborted by a hub filter mid-stream; resume, no duplicate rows |
| `A_push_whose_answer_is_lost_with_the_connection_is_applied_exactly_once` | connection dies after the server committed |
| `A_connection_lost_between_runs_is_re_established_by_the_next_run` | reconnect on the next run |
| **Resilience/MultiInstanceTests** | |
| `Every_call_may_land_on_a_different_instance_that_shares_the_signing_key` | `RoutingTransport` alternates instances per call: plan on one, pull and push on others |
| `An_instance_without_the_shared_key_refuses_foreign_tokens_and_the_device_recovers_on_the_next_run` | `G9S-TOKEN-INVALID` twice (one replan) fails the run; recovery |
| `A_signing_key_rotated_mid_pull_costs_one_replan_not_the_run` | the resume lands on an instance with another key: one replan, the run succeeds (ADR-0099) |
| **Keys/KeyTypesEndToEndTests** | |
| `Text_and_integer_keys_stay_exact_through_snapshot_delta_push_delete_and_reconciliation` | String and Int64 keys end to end (case, spaces, large values) |
| `Reconciliation_repairs_text_and_integer_key_tables_after_tombstones_were_purged` | horizon repair for non-GUID keys |
| `A_computed_column_that_changed_without_its_row_is_repaired_by_reconciliation` | computed columns in reconciliation hashes |
| **Writes/EfCoreJsonAndComplexWriteTests** | |
| `Json_documents_and_complex_properties_download_and_upload_through_the_applications_context` | owned JSON with a converter and complex scalars through the EF writer, both directions |
| `A_document_the_converter_cannot_read_rejects_only_its_row` | conversion failure → `G9S-REJ-VALIDATION` for that row only |
| **Writes/UploadOnlyLimitsAndWriteRuleTests** | |
| `Upload_only_rows_go_up_and_never_come_down_back_or_out` | `UploadOnly`: no download, reconcile, canonical rows or pokes; `ForgetUploadedRowsAsync` |
| `The_servers_row_limit_is_announced_and_the_device_batches_to_it` | Hello `MaxPushRows` |
| `The_servers_byte_limit_splits_batches_and_a_row_that_can_never_fit_is_rejected_alone` | Hello `MaxPushBytes`, byte-budget batches, `G9S-REJ-TOO-LARGE` locally |
| `A_write_rule_holds_before_and_after_every_uploaded_change` | `WriteRule` before and after |
| **Scopes/PagingCostTests** (ADR-0035) | |
| `A_snapshot_page_deep_in_a_large_part_reads_only_about_its_own_rows_of_the_tracking_table` | EXPLAIN ANALYZE of the real page at 15,000 of 20,000 rows: ≤ 3 × page per relation (15,621 without the bound) |
| `A_delta_page_deep_in_a_large_part_reads_only_about_its_own_rows_of_the_base_table` | same for a delta page (25,000 pots without the bound) |
| `A_large_key_set_refreshes_its_tables_statistics_so_a_deep_page_is_read_in_key_order_without_a_sort` | `ANALYZE` after a large build; no Sort / Bitmap Heap Scan; the part still delivers every row once, in order |
| **Recovery/ReconcileHandOverTests** (ADR-0083) | |
| `A_large_difference_is_handed_over_to_a_snapshot_and_rows_the_server_lacks_are_swept` | no FetchRows; rows the server never had swept; no `unconfirmed` left; a pending change pushed and kept; cursor set; settled |
| `A_small_difference_is_still_repaired_key_by_key` | below the ratio the repair path runs |
| `A_repair_cut_short_keeps_the_groups_it_applied` | a FetchRows stream broken after the first group: that group stays applied, the next run completes |
| Unit `Server/ReconcileHandOverTests`; TS `test/reconcileHandOver.test.ts` | the estimate within 40 % at 0.1-100 %, the decision under the options, heartbeats and their cancellation; TS cached digest = row-by-row digest, `markForSnapshot`, `reconcileStep` |
| 1.5.26 (ADR-0084): TS `test/libraryTriggers.test.ts`; `MergeColumnTests.The_merge_base_trigger_is_the_librarys_own_so_applies_skip_the_triggers`; `EpochAndRestoreTests` (theory, hand-over on a new epoch on/off); unit `ApplyStepProgressTests`, TS tracker test in `reconcileHandOver.test.ts` | a merge model has no foreign trigger, applies skip triggers and restore them byte for byte; 3,000 move-outs and a sweep in < 60 driver calls with the same dump as row by row; MovingOut steps reported; a new epoch hands over with no Reconcile call and leaves no unconfirmed row; the 10 % tail fills and the bar never goes back |
| 1.5.27 (ADR-0085): `Resilience/LinkStateTests`, unit `LinkProgressTests`, TS `test/link.test.ts`, `SignalRTimeoutTests` / `transportTimeouts.test.ts` | no fault: every sample's link ok; a stalled stream slow then ok; heartbeats alone go slow; a pull broken twice: retrying ConnectionLost 1 then 2 with the countdown falling, then ok, completed from its resume point; retries out on a time limit = `TimedOut`, on a reset = not; a dropped connection between calls = retrying 0; a link change passes the throttle; real transport limits set `TimedOut`, a caller cancel does not |
| 1.5.28 (ADR-0086): TS `test/snapshotFiles.test.ts` (hashed file, copy and merge; an older file), `test/libraryTriggers.test.ts` (set disposal vs the walk, with dirty rows, deleted app rows and pending commands), `test/protocol.test.ts` (MD5 against node:crypto at 0..299 bytes); unit `Client/SnapshotFileWriterHashTests`; `test/interop/orphanBench.test.ts` (`G9SYNC_ORPHAN_BENCH=1`) | the file's bkt/rh equal `G9CSyncDigest` and land in g9_rows as the digest would compute them; an older file leaves the cache empty; the SQL disposal leaves the database, changed keys, quarantine and revoked rows the walk leaves; the unrolled MD5 is MD5 |
| 1.5.29 (ADR-0087): `Resilience/LinkStateTests` (mid-reconcile drop, plan call lost), TS `test/link.test.ts`, `test/interop/reconcileDrop.test.ts` (real server) | a connection lost mid-reconcile: `retrying` 1..n in the Reconciling phase, reconnect, success, every changed row applied and counted once, fetches ≤ a fault-free control + 2, the next reconcile finds nothing; past the retries the run fails with NET-FAILURE; a lost plan call retries |
| 1.5.30 (ADR-0088): `Migration/RetireTablesOutsideModelTests` (PostgreSQL, both capture modes for the re-add), `Client/SqliteRetirementTests`, TS `test/retirement.test.ts` | server: a dry run changes nothing; applied, only the capture goes and the base table takes every write (TRUNCATE too) while the model's tables keep capturing; a dropped base table; queued effects, a held lock (300 ms) and a node seen within the quiet period keep everything and the old node keeps serving; re-added (startup or install script) = new id + horizon, and a device on its old cursor gets all 7 rows (5 without the horizon). Device: dry run, records/triggers gone with rows kept, fast path back, dirty rows keep all, `DropLocalTables`, only unknown-and-undefined subscriptions removed (rows kept), `TidTables` complete, re-add = new tid adopting rows |

`SyncClient.SyncUntilSettledAsync` tolerates the conservative `ResyncRequired` a freshly purged tombstone can report under parallel load (LES-0029).

Parallel tests must never call `SqliteConnection.ClearAllPools()`; use `SyncHarness.ClearPoolOf(path)` (LES-0030).

Both test assemblies initialise SQLitePCLRaw in a module initializer (`SqliteProviderInitializer`): the store no longer does it
(ADR-0032). They reference Microsoft.Data.Sqlite.Core only to inspect device files. `-p:G9SqliteBundleVersion=3.0.5` runs either
suite on the SQLitePCLRaw 3.x stack; the store binary stays compiled against 2.1.13.

A cache test must assert the cache was USED (hits), not only the final state: a forced reconcile on a device's first sync is a pull
and never touches the cache (LES-0027).

The EF tests configure the DbContext with an unreachable server (`EfScopeFixture.NeverOpened`): a provider that executed its
query instead of translating it would fail them.

Still untested: see `limitations.md`.
