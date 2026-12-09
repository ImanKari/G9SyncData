# What the integration tests prove

The requirement map: each behaviour and the test that holds it. Read it before changing a behaviour, to find the test that must move with it. Writes, EF Core, commands, revocation and later suites: `testing-proofs-2.md`.

## Sync, cursors, conflicts, the digest cache

| Class / test | Requirement |
|---|---|
| **EndToEndSyncTests** | |
| `Initial_pull_then_delta_applies_updates_deletes_inserts_and_move_outs` | snapshot, delta, tombstones, When-filter move-outs, decimal/timestamp fidelity, delta size |
| `Local_inserts_updates_and_deletes_upload_and_stop_being_pending` | capture → push → server state |
| `A_transaction_still_open_during_a_pull_is_delivered_by_the_next_pull` | P-01 / ADR-0005 snapshot exactness |
| `A_unique_violation_rejects_only_the_offending_row_with_its_real_sqlstate` | ADR-0017 bisection, rejection lifecycle |
| `Column_merge_keeps_a_server_edit_and_applies_a_device_edit_to_another_column` | ColumnMerge |
| `A_broken_download_resumes_from_the_last_staged_page` | resumable pull |
| `A_lost_push_acknowledgement_is_retried_without_duplicates_or_rejections` | push idempotency |
| `A_client_behind_the_tombstone_horizon_reconciles_and_removes_deleted_rows` | horizon → reconciliation |
| `An_unrelated_long_transaction_does_not_keep_clients_beyond_the_tombstone_horizon` | exact horizon check under a pinned xmin (2026-09-16 bug) |
| `Unsubscribing_deletes_only_rows_no_other_subscription_holds` | membership, move-out policy |
| `A_change_uploaded_by_one_device_reaches_another_device` | multi-device |
| **ServerPipelineTests** | |
| `An_app_validator_rejects_rows_with_its_own_code_while_the_rest_upload` | validators; app codes reported (2026-09-16 bug) |
| `A_transformer_rewrites_uploaded_values_and_the_device_receives_the_canonical_row` | transformers, canonical rows |
| `Delete_and_post_commit_handlers_see_exactly_the_committed_keys` | delete and post-commit hooks |
| `A_custom_conflict_resolver_accepts_rejects_or_keeps_the_server_row_per_row` | Custom policy, per-row decisions |
| `Last_writer_wins_compares_the_device_edit_time_with_the_server_change_time` | LastWriterWins, HLC |
| `Client_wins_applies_the_device_edit_over_a_newer_server_edit` | ClientWins |
| `Too_many_rejections_roll_back_the_push_and_name_the_refused_rows_so_the_device_parks_them_at_once` | `MaxRejectionsPerPush`, ADR-0078: parked in ≤ 3 pushes |
| `Too_many_rejections_from_a_server_that_does_not_name_them_are_still_split_until_the_valid_rows_get_through` | ADR-0063 halving against an older server (`PushResultFilter`) |
| **CrossTableWriteScopeTests** (1.5.22) | |
| `Parents_queued_before_all_their_children_and_cut_apart_by_the_batch_size_all_land_in_one_run` | ADR-0080 second round, one batch |
| `More_parents_alone_than_one_push_may_reject_are_named_parked_at_once_and_land_with_their_children` | ADR-0078 + ADR-0080 together, ≤ 6 pushes |
| `A_parent_that_no_later_row_can_bring_into_scope_stays_parked_after_its_one_more_push` | once per run; the next run sends nothing |
| **EfCoreRowWriterTests** (1.5.22) | |
| `Many_new_rows_of_an_ordered_table_are_written_together_not_one_SaveChanges_per_row` | ADR-0079: 300 rows, ≤ 2 saves |
| `Two_new_rows_claiming_one_value_are_written_apart_so_only_the_second_is_refused` | a second claim starts a new run |
| `A_release_and_its_claim_inside_a_bulk_upload_still_keep_their_device_order` | an update of an indexed column goes alone |
| `Rows_whose_parent_is_missing_are_refused_together_before_any_statement_fails` | ADR-0081: 40 orphans, 0 failed statements |
| `OrderedSegmentsTests` (unit), `UniqueIndexIntrospectionTests` | run rules; predicate columns from `pg_get_expr` |
| `CrossTableWriteScopeTests.Parents_resequenced_next_to_their_children_*`, `js/…/test/resequence.test.ts` | `ResequencePendingAsync` |
| `A_connect_gate_refuses_an_outdated_app_with_a_stable_code` | connect gates, `G9S-VER-UPGRADE` |
| `A_download_only_table_never_captures_or_uploads_device_edits` | `DownloadOnly` |
| **SubscriptionLifecycleTests** | |
| `A_permission_change_reconciles_and_removes_rows_the_user_may_no_longer_see` | auth hash → reconcile (plan P-11) |
| `A_forbidden_subscription_is_reported_and_marked_failed_while_the_rest_sync` | subscription filter, failure keys |
| `A_row_moved_out_of_a_subscription_scope_is_removed_by_reconciliation` | scope limitation and its repair |
| `An_expired_ephemeral_subscription_releases_only_rows_no_other_subscription_holds` | ephemeral TTL, shared membership |
| `A_column_the_server_starts_serving_is_backfilled_without_redownloading_rows` | column negotiation + backfill across a deployment |
| `Rows_already_on_the_device_are_adopted_and_only_differences_move` | adoption + `MarkDirtyAsync` migration path |
| **EngineBehaviourTests** | |
| `Post_steps_run_after_the_data_and_progress_never_goes_backwards` | post steps, monotonic progress |
| `A_user_run_preempts_a_background_run_which_is_queued_again` | pre-emption, re-queue (ADR-0020) |
| `Status_reads_answer_during_a_run_and_identical_queued_requests_coalesce` | P-20 status reads, coalescing |
| `Preempting_a_run_cancels_it_outside_the_queue_lock` | a cancellation callback that re-enters the engine completes (LES-0036; failed with a 5 s timeout before) |
| `A_user_run_preempts_a_background_run_only_after_its_push_batch_is_answered_so_the_batch_is_sent_once` | no pre-emption inside a push batch (ADR-0097; 2 pushes of one batch before) |
| **SignalRTransportTests** (each over JSON and MessagePack, ADR-0039) | |
| `A_device_downloads_and_uploads_over_a_real_signalr_connection` | SignalR transport, streams both ways, reconciliation |
| `A_server_refusal_reaches_the_client_with_its_stable_code` | error envelope through `HubException` |
| `A_committed_server_change_pokes_devices_holding_the_table` | LISTEN → notifier → groups → client event |
| `Json_and_MessagePack_clients_of_one_server_hold_the_same_rows_and_the_binary_one_uses_fewer_bytes` | identical rows; MessagePack < 85% of JSON's bytes (no base64) |
| **FrameLayoutNegotiationTests** (ADR-0040) | |
| `Clients_asking_for_either_frame_layout_get_it_for_every_frame_and_end_with_the_servers_rows_through_pull_push_reconcile_and_fetch` | a recording transport checks the layout byte of every pull, reconcile and fetch frame; the rows equal the server's after each step (mutation-checked: a fetch path ignoring the request fails it) |
| `A_request_that_does_not_state_a_layout_gets_row_wise_frames_…` | an older client (no `FrameVersion`) gets layout 1 |
| **Migration/DotmimCutoverTests** (ADR-0038) | |
| `Offline_work_from_the_Dotmim_era_reaches_the_server_once_and_the_device_then_syncs_normally` | a device file with Dotmim's exact triggers, tracking and scope tables: triggers and tables dropped, unsent upserts and deletes imported, pushed once; later deltas and local edits work |
| `Cutting_over_twice_and_syncing_in_between_uploads_nothing_twice` | idempotent cut-over |
| **G9SyncData.Tests / Client/SqliteDotmimRetirementTests** (ADR-0038) | only Dotmim's triggers go (a look-alike app trigger and an app audit trigger stay; identification by name AND body); unsent work becomes pending with distinct push sequences; running again changes nothing; scope tables go once no tracking table is left and downloads skip triggers again (event 20110 before, none after); options; a database without Dotmim is untouched; tables outside the model are refused |
| **G9SyncData.Tests / Protocol/RowBatchColumnLayoutTests** (ADR-0040) | 300 random frames (every op, key type, column type, nulls) read identically in both layouts and convert back byte for byte; empty frames and sections; 20,000 damaged bodies raise only `FormatException`; a page of field-app pots is < 90% as large |
| **G9SyncData.Tests / Client/SqliteApplyValueTests** | every column type (GUID, Int64 and String keys × decimal as text × DateTime as ticks) is stored in the exact form the app reads — including '' and a zero-length blob — through the allocation-free apply |
| **G9SyncData.Tests / Client/SqliteSyncStoreTests** `Rows_marked_dirty_together_each_get_their_own_push_sequence` | LES-0039: `MarkDirtyAsync` of many rows gave them one `local_seq`, which the server's staging index refused (23505) |
| **G9SyncData.Tests / Abstractions/AbstractionsTests** | the span digest equals the string digest; `G9CMd5` matches the RFC 1321 vectors and the platform MD5 for inputs of 0–300 bytes |
| **ServerFeedAndTelemetryTests** | |
| `Server_code_reads_the_exact_change_stream_of_a_table_page_by_page` | change feed (ADR-0018) |
| `Client_and_server_publish_run_and_row_metrics_and_activities` | telemetry (ADR-0019) |

| **Scopes/EfCoreScopeTests** (ADR-0029) | |
| `An_EF_query_scope_delivers_exactly_what_the_equivalent_SQL_scope_delivers_in_snapshots_and_deltas` | EF scope ≡ SQL scope over pages, inserts, edits, soft deletes, moves |
| `The_application_query_filters_decide_what_a_device_receives` | a named EF query filter applies to sync visibility |
| `Revoking_a_membership_removes_exactly_the_revoked_rows_once_the_permission_stamp_changes` | revocation without re-initialisation; pins the "stamp needed" rule |
| `Uploads_are_authorised_by_the_EF_query_before_and_after_the_change` | push authorisation through a provider scope (insert outside, move out) |
| `A_provider_parameter_named_like_a_declared_parameter_keeps_the_provider_value` | EF 10 names `@SiteId`; the binder must not rebind it (asserts the premise too) |
| `A_scope_query_over_the_wrong_entity_stops_the_server_at_startup` | startup probe, entity/table check |
| `A_scope_query_over_a_table_the_database_lacks_stops_the_server_at_startup` | two probes (LES-0023) |
| `With_provider_validation_off_a_broken_scope_fails_the_device_sync_instead_of_the_deployment` | the opt-out's behaviour |
| **Scopes/KeySetTests** (ADR-0030) | |
| `A_provider_snapshot_is_paged_through_one_key_set_that_is_released_when_the_part_completes` | multi-page key-set part, release |
| `Identical_parts_requested_concurrently_share_one_build` | advisory-lock single build, content identity |
| `A_key_set_lost_mid_part_is_rebuilt_and_no_row_is_skipped_or_repeated` | loss detection, rebuild, exact continuation |
| `A_row_changed_after_the_build_is_left_to_the_next_delta_which_applies_the_scope_live` | the build-snapshot guard; a moved-out row is never sent |
| `An_idle_key_set_is_swept_with_its_keys_and_a_later_read_rebuilds_it` | sweep, recovery |
| `Reconciliation_pages_a_provider_scope_through_a_transaction_local_key_table` | multi-page reconciliation, revocation |
| `A_SQL_template_scope_uses_a_key_set_unless_configured_otherwise_and_delivers_the_same_rows` | both template paths agree |

| **Caching/DigestCacheIntegrationTests** (ADR-0024) | |
| `Changes_made_since_an_entry_was_valid_are_applied_and_a_second_reconciliation_is_served_from_the_cache` | incremental edit, delete, insert, move out of scope, When failure; hit asserted |
| `A_change_in_another_table_the_scope_reads_forces_derivation_instead_of_a_stale_answer` | dependency tables via EXPLAIN VERBOSE (LES-0026); hit asserted |
| `A_delete_whose_tombstone_was_purged_after_the_entry_is_still_removed` | tombstone horizon check |
| `More_changes_than_the_incremental_limit_are_derived_and_still_exact` | `MaxIncrementalKeys` fallback |
| `A_scope_reading_a_table_that_is_not_synced_is_never_cached_and_stays_correct` | untracked dependency → not cached |
| **G9SyncData.Tests / Server/DigestCacheTests** | XOR bookkeeping vs recomputation after 5,000 random operations (Guid, Int64, String keys); check-out exclusivity; later snapshot wins; LRU byte ceiling; MaxAge |
