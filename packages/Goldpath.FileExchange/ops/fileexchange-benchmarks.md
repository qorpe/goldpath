# Goldpath.FileExchange — measured performance (FileExchange RFC §6, §7)

The first FileExchange table (GA gate G13 Part 2/4, #632). The FileExchange RFC §6 names lag, quarantine depth and
reprocess counts as the rail's operational signals, and §7 the replay and quarantine-continues proofs; these are the
first numbers behind them.

Profile: a cloud sandbox container, 4 vCPU (Intel Xeon @ 2.10 GHz), 15 GB, Docker 29.9.3, .NET SDK 10.0.116,
PostgreSQL 17 (`postgres:17-alpine`, which resolved to the locally cached 17.11 image because Docker Hub rate-limited
the pull) in Testcontainers on the same host. Measured 2026-12-13 on `main@bac732d` plus the bench class itself (no
package code differs). Command: `scripts/bench-fileexchange.sh` (tests: `FileExchangeBenchTests`, Trait
`Category=Bench`, run alone in its own collection). This is a development profile and a local run, not a CI run: the
CI reference profile is measured at the rc.1 re-baseline (#345).

What runs: the public `GoldpathFileRailEngine` on `GoldpathEfFileLedger`, with one declared rail (`payments-daily`: a
header line, a `;`-separated parser, a row rule that checks the account against reference data, and a handler that
counts). N = 10,000 data rows per file. Re-run and update this file whenever the engine's row loop or the EF ledger's
queries change.

| Proof | Budget | Measured (2026-12-13) | Verdict |
|---|---|---|---|
| A clean file of 10,000 rows | — (baseline) | **32.5 s ≈ 307 rows/s** (3.25 ms/row) | `Processed == 10,000`, asserted |
| The replay of that file (the same name and content again) | — (baseline) | **11.7 s ≈ 857 rows/s** | 0 applied and `SkippedAsDuplicate == 10,000`, asserted |
| A file of 10,000 rows, 1% quarantined (every 100th row names an unknown account) | — (baseline) | **34.1 s ≈ 293 rows/s** | 100 quarantined, 9,900 applied (the batch continued), quarantine depth 100, asserted |
| The reprocess of that file after the fix (the accounts added to the reference data) | — (baseline) | **11.6 s** for the whole file | only the 100 retried and applied, 9,900 skipped, quarantine depth back to 0, asserted |

No accepted RFC declares a FileExchange budget, so the Budget column says "— (baseline)" and no fact asserts a time.
Each fact asserts only that the work it timed is the work the row names.

**Two runs, same profile, same commit:** clean 32.5 s / 29.6 s; replay 11.7 s / 10.9 s; quarantine 34.1 s / 30.9 s;
reprocess 11.6 s / 10.5 s. The largest spread is about 10% (the reprocess and the quarantine run). The table holds
run 1.

**The measured path is the guarded one.** The replay row is the ledger answering every line as already processed,
with the hash it was processed with. With the EF ledger's `GetProcessedHashAsync` made to answer `null` for every row
(a throwaway edit, not committed), both facts fail: the replay re-runs the handler and the ledger's primary key then
refuses the second mark (`23505 PK_GoldpathFileProcessed`). So the table cannot be produced by a path that skipped the
duplicate check.

## Reading the numbers

- **A row costs three round trips on a clean file.** The engine reads the row's processed mark (with its content hash,
  #482) before anything applies, then marks it processed with its hash and looks for a quarantine record to clear. The
  EF ledger opens a scope for each of the three, so about 3 ms a row on this profile is the price of a
  per-row durable mark: a crash at any row resumes from the next one, and a redelivery applies nothing twice. 307 rows/s
  is about 1.1 million rows an hour on one rail; at that rate (extrapolated, not measured) a nightly settlement file of
  100,000 rows takes about five and a half minutes.
- **A replay costs one round trip a row.** It reads each mark and stops there, which is why it runs at almost three
  times the clean rate. A duplicate-file storm (the runbook's "transport re-delivered a file already ingested") costs
  about a third of the original ingest, not the same again.
- **A quarantined row costs about what an applied row costs.** It is the mark's read and the quarantine upsert (a read
  and a write) instead of a mark and a release check: three round trips either way, so 1% quarantined moves the clean
  rate by less than the run-to-run spread.
- **A reprocess is the replay plus the retried rows.** The 9,900 rows already applied are skipped at the replay rate
  and the 100 fixed rows apply at about the clean rate (one more round trip each, to delete their quarantine record); the quarantine depth the runbook watches returns to 0 in the same
  run.
- **The rows are read one by one on purpose.** The engine reads every line's mark before it applies any line, so a
  different file delivered under a known name is refused whole (#482). A bulk read of the marks would cut the read half
  of each row; it is an engine change, not a measurement, and no budget asks for it yet.

## Where the numbers come from next

The monthly `bench.yml` runs `Category=Bench&Category!=Oracle`, so it picks `FileExchangeBenchTests` up on its next
run with no workflow change; its numbers stay in that run's artifact until Part 4/4 of G13 (#345) makes them
committable. No Oracle column: G7 owns those. Messaging's table is Part 3/4, after G5's second engine.
