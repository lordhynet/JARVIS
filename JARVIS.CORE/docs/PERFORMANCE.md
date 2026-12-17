# Runtime performance baseline and soak runbook

## Synthetic baseline

Run `scripts/measure-runtime.ps1` only against a local PostgreSQL instance. The test-only generator creates a randomly named database, applies migrations, loads synthetic data, records the metrics below, then drops that database. It requires an explicit `JARVIS_PERF_TEST_POSTGRES` connection string targeting `localhost`/loopback and the `postgres` database. The script refuses a remote host or a different database; it does not read `appsettings.json`, call an AI provider, or touch production data.

The generated load contains 200 sessions × 500 messages, 2,000 learning cards, 500 completed agent runs and a runtime document with 700 synthetic voice turns (each text is capped below the application’s transcript limit). The test writes a JSON report to the system temporary directory and prints it. The current report measures a transactional transcript write. Earlier reports measured the duration of the retired voice repair sweep.

### Latest measured baseline

| Measurement | Result |
|---|---:|
| Runtime document size | 6,063,976 bytes (5.78 MiB) |
| `UpdateAsync` `RuntimeLockWait` p50 / p95 | 950.858 / 1,651.895 ms (12 samples) |
| Runtime bytes histogram p50 / p95 | 6,063,976 / 6,063,977 bytes (12 samples) |
| `AudioOwnership.CurrentAsync` p50 / p95 | 756.372 / 1,035.513 ms (25 samples) |
| Companion prepare p50 / p95 | 8,489.454 / 9,818.578 ms (10 samples) |
| Historical pending voice repair / idle repair | 3,939.162 / 500.870 ms |
| Idle worker database calls per minute | 714.94 (60-second observation) |

Dataset and report date: 16 November 2026, disposable PostgreSQL 17 on loopback, 200 sessions × 500 messages, 2,000 learning cards, 500 completed agent runs, 700 synthetic voice turns. Harness passed 1/1. JSON report: `%TEMP%/jarvis-runtime-measurement-34960.json` on the measurement workstation. The run took about 4m22s. No production system or paid provider was used.

### Extraction threshold

The decision sentinel is either (a) `RuntimeLockWait` p95 above 50 ms or (b) serialized runtime JSON above 10 MiB. This run crosses the latency sentinel (1,651.895 ms p95) while staying below the size sentinel (5.78 MiB). The current instrument records elapsed time through context creation, privacy-gate acquisition and runtime row-lock acquisition, so it is not a pure PostgreSQL row-lock wait measurement. Decision: do not extract tables from this single synthetic run. First profile those phases separately and repeat on the intended isolated deployment-class host with representative concurrency. If p95 still exceeds 50 ms there, a targeted relational extraction is justified; compare before/after using this harness. No extraction was performed in Item 2.

## Voice hot-path profile

Run `scripts/measure-runtime.ps1 -VoiceProfile` on a quiet host with a separate loopback PostgreSQL instance started with `shared_preload_libraries=pg_stat_statements`. Use the same `JARVIS_PERF_TEST_POSTGRES` connection settings as the baseline. The script creates the extension in the disposable database and takes before/after [statement counter snapshots](https://www.postgresql.org/docs/17/pgstatstatements.html) filtered to that database. Capture CPU and available memory when comparing runs.

The profile uses pooled connections and disables Core background workers. After five warm-up calls per operation, it measures 200 successful lease checks, 200 companion preparations with fresh request IDs and 200 runtime updates. The clock stays fixed so the synthetic lease and device remain eligible throughout the run. Application timings include transfer and materialization. PostgreSQL statement times measure server-side execution. The row-lock query timing includes loading the runtime document.

On 16 November 2026 the profile used a Windows 11 Pro workstation with a Core i7-1185G7 (4 physical cores, 8 logical CPUs), 15.7 GiB of physical memory and a Docker Desktop VM with 7.6 GiB and 8 logical CPUs. The runtime document was about 6.06 MB in both runs. Other workloads on the workstation make elapsed times approximate. The statement counts are taken from the isolated database.

The baseline performed four full runtime reads and one locked runtime read per companion preparation. The four reads took 310.6 ms p50 to load and 46.5 ms p50 to deserialize, measured separately across 800 calls. The session-candidate query averaged 405.2 ms in PostgreSQL. The selected session query also repeated transcript data across the checkpoint join and averaged 379.4 ms in PostgreSQL as the fixture accumulated checkpoints. The runtime-update save phase took 1,172.7 ms p50 for writes, while PostgreSQL's measured update averaged 78.5 ms. These timings include client and transfer costs and cannot isolate database lock contention.

| Measurement | Before | After |
|---|---:|---:|
| Companion preparation p50 / p95 | 3,004.6 / 4,531.4 ms | 1,270.9 / 2,068.8 ms |
| Per-frame lease check p50 / p95 | 30.2 / 42.6 ms | 26.9 / 35.0 ms |
| Runtime update p50 / p95 | 1,477.6 / 2,224.1 ms | 1,486.7 / 2,199.0 ms |
| Full runtime reads during 200 preparations, excluding the locked claim read | 800 | 0 |
| Session-candidate query, PostgreSQL mean | 405.2 ms | 217.8 ms |

The preparation change projects device and lease fields, and counts messages directly from their stored JSON text. Median preparation fell by 57.7% in this synthetic test. Both runs still validated each frame through PostgreSQL, and the frame-check timings show run-to-run variation. The locked claim read and selected-session transcript query remain part of preparation.

### Realtime frame authorization

Each realtime connection caches its authoritative lease for audio forwarding. The monitor starts a refresh every 500 ms. A snapshot expires one second after the refresh began or when the lease expires, whichever comes first. Committed lease revocation, ownership loss and erasure invalidate matching snapshots in the same Core process. Changes made by another Core process are detected by the next refresh or the freshness deadline.

Provider connection and Core tool dispatch still verify the lease with PostgreSQL. The profile retains the authoritative check for comparison and measures 200 batches of 1,000 in-process frame checks. It asserts that the cached batches issue zero PostgreSQL statements. The timings cover lease validation only. Network, provider, and device playback delays require separate measurement.

| Measurement | Result |
|---|---:|
| Authoritative lease check p50 / p95 | 27.777 / 37.434 ms |
| Cached batch of 1,000 checks p50 / p95 | 0.079 / 0.118 ms |
| SQL SELECT statements in 200 authoritative checks | 800 |
| SQL statements in 200,000 cached checks | 0 |
| Companion preparation p50 / p95 | 1,158.1 / 2,055.4 ms |
| Runtime update p50 / p95 | 1,444.7 / 2,126.5 ms |

The 16 November 2026 result uses the same workstation and workload as the previous profile. The cached timing excludes refreshes, which run independently of frame traffic.

### Atomic transcript write

After removing the recurring transcript and orphaned-lease repair sweeps, the default harness passed on disposable PostgreSQL 17. With a 6,063,976-byte runtime document it measured one transactional transcript write at 2,979.90 ms and 681.91 idle worker database calls per minute over 60.01 seconds.

## Seven-day owner soak

This is a runbook for the owner. Do not run it against production or leave Core exposed beyond the LAN for the soak.

1. Create an isolated local PostgreSQL database and a dedicated non-production Core configuration. Keep all real provider keys absent; use the existing fake provider/test mode for automated requests.
2. Run the synthetic harness once and save its JSON output with the date and source commit. Confirm the isolation safeguards and database cleanup succeeded.
3. Start the isolated Core build and exercise local, non-paid flows by creating sessions, appending ordinary messages, querying `CurrentAsync`, preparing a companion session, and writing synthetic transcripts through the test harness. Use synthetic inputs throughout the soak.
4. Keep the service and database on the same test machine for seven days. Record daily uptime, runtime document size, database storage, error count, and any measured lock wait. Restart Core once during the window and confirm the isolated data remains readable.
5. At the end, rerun the synthetic harness against a fresh isolated database, compare the JSON metrics with the starting report, and note any drift.
6. Stop the test services, remove the isolated database and test secrets, and record the owner-run dates, commit, and results here. Do not claim the soak complete until all seven days are observed.

Owner soak status: not started. No soak was run as part of the code change.

## Learning store, FG-00-Q (ADR 0063), 7 December 2026

Isolated PostgreSQL 17, synthetic data, pooled connections, no background workers, 5 warm-up and 50 measured samples per size.

**Training correction, deletion and full hydration** (`Measure_training_correction_deletion_and_rebuild_with_unrelated_learning_state`):

| Cards | Correction p95 | Deletion p95 | Full learning hydration p95 | Cohesive rebuild p95 |
|---|---|---|---|---|
| 1,000 | 147 ms | 241 ms | 373 ms | 784 ms |
| 2,000 | 128 ms | 145 ms | 810 ms | 1,368 ms |
| 10,000 | 87 ms | 125 ms | 1,751 ms | 3,288 ms |

Single-card updates meet the 250 ms target; anything hydrating the whole learning set does not, which ADR 0063 addresses.

**ADR 0063 read ports** (`Measure_learning_ports_and_capture_plans`; 1% Lab cards, one review and one training attempt per card):

| Cards | 65 cards by id p95 | Lab cards and reviews p95 | Attempted state of 65 questions p95 |
|---|---|---|---|
| 1,000 | 46.5 ms | 73.2 ms | 42.3 ms |
| 2,000 | 38.1 ms | 49.2 ms | 40.4 ms |
| 10,000 | 25.6 ms | 55.3 ms | 66.7 ms |

The Lab review lookup uses `IX_RuntimeLearningRows_ReviewCard` (the lower-case card id expression).

**ADR 0063 hot paths** (`Measure_learning_hot_paths`; every card due, 1% Lab and 1% private cards, one review and one attempt per card):

| Cards | core_context due p95 | Recall next card p95 | Recall rating p95 | Drill start p95 |
|---|---|---|---|---|
| 1,000 | 37.7 ms | 42.2 ms | 79.7 ms | 201.8 ms |
| 2,000 | 44.1 ms | 42.7 ms | 98.4 ms | 246.6 ms |
| 10,000 | 34.3 ms | 32.9 ms | 57.0 ms | 209.3 ms |

The drill start is a spaced-review drill over 65 due question cards (Databases). The target is p95 below 250 ms at 10,000 cards, and it
holds for all four. The drill start is the closest to the target (246.6 ms at 2,000 in this run), so it is the path to watch. Before ADR 0063 each of these paths hydrated the
whole learning store (1.75 s p95 at 10,000).

Raw samples and plans: `claude-review/EVIDENCE_LEARNING_PERF_2026-12-07.json`, `EVIDENCE_LEARNING_PORTS_2026-12-07.json` and
`EVIDENCE_LEARNING_HOT_PATHS_2026-12-07.json`.

## Slower repeat comparison (ADR 0085), 17 December 2026

`Measure_slower_repeat_with_training_history`: isolated PostgreSQL 17 on a shared workstation, synthetic attempts with one answer of about
1,500 characters each, 5 warm-up and 50 measured samples per size. Each cell is p50 / p95.

The comparison needs to know whether a technical answer came after the practice answer. At first it loaded the whole training history to
find out, inside the coaching update, which other writers wait for. It now reads only that session's submission times.

| Training attempts | Save, ordinary exercise | Save, slower repeat: before | After | Ask again: before | After |
|---|---|---|---|---|---|
| 0 | 93 / 233 ms | 78 / 110 ms | 113 / 315 ms | 64 / 95 ms | 84 / 324 ms |
| 500 | 77 / 130 ms | 132 / 179 ms | 89 / 119 ms | 124 / 165 ms | 75 / 101 ms |
| 2,000 | 75 / 140 ms | 397 / 707 ms | 99 / 162 ms | 379 / 603 ms | 89 / 136 ms |
| 10,000 | 63 / 106 ms | 1826 / 2518 ms | 143 / 252 ms | 1812 / 2266 ms | 129 / 259 ms |

10,000 attempts is the limit. The ordinary column is from the second run. The host was busy and noisy: in the second run the p95 with no
history at all was over 250 ms, so treat the p95 values as approximate. The query still reads every attempt row to find the session, so the
cost still grows with history, at a much lower rate. No index was added.

Raw values: `claude-review/EVIDENCE_SLOWER_REPEAT_2026-12-17.json`.

### The delivery overview

`Measure_delivery_overview_with_training_history`: the overview of 30 sessions, each with a slower repeat, on the same kind of setup with 5
warm-up and 50 measured samples per size. Each cell is p50 / p95.

| Training attempts | First run: whole history loaded | One query for each session | Second run: whole history loaded | One query for all 30 |
|---|---|---|---|---|
| 0 | 108 / 193 ms | 187 / 308 ms | 122 / 360 ms | 124 / 275 ms |
| 500 | 151 / 221 ms | 250 / 410 ms | 209 / 448 ms | 115 / 181 ms |
| 2,000 | 360 / 561 ms | 539 / 821 ms | 538 / 804 ms | 129 / 212 ms |
| 10,000 | 1,547 / 2,348 ms | 1,836 / 3,079 ms | 2,232 / 3,182 ms | 192 / 486 ms |

Loading the whole history is how the overview worked before the times were read on their own. Compare each version with the whole-history
column of its own run, because the host was busy and the two runs differ. One query for each session, the first version of that change, had
a higher p50 than loading everything at every size. The overview now reads all its sessions' times in one query. At 10,000 attempts its p95
is still above 250 ms.

Raw values: `claude-review/EVIDENCE_DELIVERY_OVERVIEW_2026-12-17.json`.
