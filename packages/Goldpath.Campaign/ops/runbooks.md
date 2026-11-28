# Goldpath.Campaign — runbooks (campaign RFC §8: runbook or it didn't happen)

Verbs live at `/goldpath/admin/campaign` (create/pause/resume/abort/throttle — EVERY verb is
audited to `GoldpathCampaignAudit`). Item replay lives in the JOBS console (`replay-items`);
the pacer's run health lives on the goldpath-jobs dashboard. This board owns the GOVERNOR.

Alert rules: [`alerts.yaml`](alerts.yaml) (#295), each carrying a `severity` from the family's
scheme (critical | major | minor — [dashboard-and-alerts.md](../../Goldpath.ServiceDefaults/ops/dashboard-and-alerts.md))
and a `runbook_url` to the item below that answers it:

| Alert | Severity | Item |
|---|---|---|
| `GoldpathCampaignLeaderStalled` — no pacer tick for more than 60 s | critical | [14](#14-the-pacer-stopped-ticking) |
| `GoldpathCampaignNoLeader` — no process exports a tick, for 2 min | critical | [14](#14-the-pacer-stopped-ticking) |
| `GoldpathCampaignAckTimeouts` — over 5 % of acceptances time out, for 10 min | major | [8](#8-acceptances-piling-up-r21) |
| `GoldpathCampaignFailureRatio` — over 20 % of attempts fail (retries included, at least 100), for 10 min | major | [5](#5-failed-items--poisoned-targets) |
| `GoldpathCampaignSuspended` — the pacer suspended a campaign by its failure ratio in the last hour | major | [16](#16-a-campaign-suspended-by-its-failure-ratio-r36) |
| `GoldpathCampaignOrphansRereleased` — re-releases over 1 % of releases, for 15 min | minor | [9](#9-orphaned-releases-being-published-again-r26) |
| `GoldpathCampaignRepairQueueGrowing` — an item failed terminally in the last hour | minor | [5](#5-failed-items--poisoned-targets) |

## 1. Release rate ≠ configured TPS

- The `released/s` line should track the campaign's `Tps` within a leader tick or two.
- Rate is ZERO: `GET /{id}` — `State` Ready? The campaign is **waiting for its start, not
  stuck** (R3.1): the snapshot is complete and `startAt` (UTC) is still ahead; it starts on
  its own (§11 to move it). `WindowOpenNow` false? Then the window is doing its job
  (§4 if that surprises you). `State` Paused? Read `LastVerb` — either an operator or
  the TARGET CEILING paused it (the verb text says which; resume or abort is a decision,
  not a default). Quota exhausted? `ReleasedToday` vs `DailyQuota` on the same view.
- Rate is LOW but nonzero: in-flight is pinned (§2) or the leader is starving — check
  the pacer run on the JOBS dashboard (a dead fleet means no leader; the next fire
  takes over from the watermarks, nothing is lost).

## 2. In-flight pinned at MaxInFlight

- The pacer is deliberately holding releases: consumers terminal-stamp slower than the
  release rate. This is the BROKER-PROTECTION governor working, not a bug.
- Scale the consumer fleet, or accept the pace. Raising `MaxInFlight` via
  `POST /{id}/throttle` moves the pressure to the broker/provider — a decision, so it
  lands in the audit with your name on it.

## 3. Gateway screaming / provider rate-limits mid-campaign

- `POST /{id}/throttle {"tps": <lower>}` — the LIVE row is re-read every leader tick;
  the new ceiling takes effect within ~250ms, no restart, no redeploy (D6).
- Set `suspendOnFailureRatio` on the policy (create or throttle, R3.6) and the pacer stops the campaign
  itself once a failing system crosses it, before anybody is paged: item 16.
- Several campaign types call the same struggling system: lower that target system's shared
  ceiling instead (item 15), one change for every campaign that calls it.
- The old→new policy lands in `LastVerb` AND the audit trail; the released items already
  on the wire drain through the sink.
- Provider hard-down: `POST /{id}/pause` — in-flight items drain, nothing new releases;
  resume when the provider recovers. Pause means now (R2.6): an item message still on the
  queue reaches a consumer that claims nothing, so only the calls already in flight finish
  — at most one per consumer slot. Measured on a real broker (S-FLEET-04, two hosts, eight
  slots, a 600 ms device): no claim after the pause committed, the fleet quiet within 423 ms,
  against a 3-second acceptance bar ([campaign-benchmarks.md](campaign-benchmarks.md)).

## 4. "The campaign isn't sending" (but the window is closed)

- `GET /{id}` — `WindowOpenNow` false + `window_closed_ticks` climbing = CORRECT
  behaviour: the send window (e.g. 09:00–18:00 Europe/Istanbul) is closed.
- Sending outside the window is a policy change: `POST /{id}/throttle` with
  `"clearWindow": true` (audited) — or wait for the window; the campaign's budget does not refill
  while its window is closed, and no bucket holds more than one tick's refill plus the fraction
  it carries (#292), so the morning does not open with a burst. (The ceiling holds for every
  second of ticks when `LeaderTick` divides one second, as the default 250 ms does; any other tick
  lets a second release up to one more tick's refill.)

## 5. Failed items / poisoned targets

- `GET /{id}/outcomes` first — how the failures split by error code (the 20 most frequent;
  `failedCodesTruncated` says when there are more). Four thousand failures of which three
  thousand five hundred are `ACK_TIMEOUT` is a target system that stopped answering, not four
  thousand bad targets. It is two grouped counts over the campaign's items: about 100 ms on a
  1M-item campaign (`campaign-benchmarks.md`), so do not script it in a tight loop.
- `GET /{id}/failures?afterSeq=` — Seq, the handler's error text and its `errorCode`, 500 at
  most per page. Walk the whole set by passing the last `seq` of a full page as `afterSeq`; a
  short page is the end. The same items sit in the
  JOBS repair queue (filed by the completing slice, or immediately when a claim went
  stale): replay from THERE (`replay-items`) — one repair discipline for the whole asset.
- "interrupted mid-flight" errors are the claim-repair story: the consumer died between
  claim and outcome — the provider MAY have received it. Confirm on the provider side
  before replaying; that is exactly why it did not silently re-send.
- Replay success heals the campaign counters (FailedCount decrements); the campaign
  state stays `CompletedWithFailures` — the completion evidence is history, not a lie.

## 6. Abort discipline

- `POST /{id}/abort {"reason": "..."}` — the reason is REQUIRED (it becomes evidence).
  Unreleased/unclaimed items terminal-stamp `Aborted`; items a consumer already CLAIMED
  finish their in-flight call and drain through the sink — an abort never yanks a
  half-made external call.
- After the drain, item states answer precisely: how many went out, how many succeeded,
  how many were never attempted.

## 7. Ceiling breach (campaign paused by the guard)

- `State=Paused` + `LastVerb` starting with "goldpath: target ceiling" — enumeration found
  MORE targets than the type's `MaxTargets`. At L4 scale that is an outage guard, not
  an inconvenience.
- Narrow the selector parameters (create a new campaign) or raise the type's ceiling in
  CODE (PR review — the ceiling is a decision) — then resume or abort this instance.

## 8. Acceptances piling up (R2.1)

- `AwaitingAck` growing on the items drill-down, `goldpath_campaign_ack_timeouts_total`
  climbing — the target system accepted and never answered, or its answers cannot reach
  `MapGoldpathCampaignCallbacks`. Check the surface first: reachability, then what it
  answers the target system —
  - `401` — the signature is missing, stale or wrong (`goldpath_campaign_callbacks_rejected_total`
    climbs with it): the sender's secret is not one of the type's active secrets (a rotation
    half done — §10), it signs a different path than it sends (a proxy that rewrites the
    prefix), or its clock is more than `CallbackTimestampTolerance` (5 minutes) off;
  - `404` — the campaign in the path is not of that type, or no item of it carries the
    correlation id and none is in flight that could;
  - `202` — published, or PARKED: the answer outran its acceptance and settles when the
    acceptance lands (`goldpath_campaign_callbacks_parked_total`). Parks nobody claims expire
    after `StaleClaimAfter`;
  - `200` — the item already settled; the repeat changed nothing.
- Nothing is lost while you look: the sweep turns every missed deadline into a RETRYABLE
  failure (`ACK_TIMEOUT`), the ladder re-releases it, and exhaustion lands in the repair
  queue — never in a silent success. On a campaign the pacer no longer releases (aborted,
  expired, finished — a replay) the timeout is terminal at once and filed for repair. A
  second attempt is a new acceptance with a new correlation id.
- A campaign that stalls with `AwaitingAck` at `MaxInFlight`: without `MaxAwaitingAck`, every
  acceptance holds an in-flight slot until its answer or its deadline. Set `MaxAwaitingAck`
  (the governor's `max awaiting ack`, or `POST /{id}/throttle {"maxAwaitingAck": <n>}`;
  audited), so `MaxInFlight` keeps limiting the live calls into the target system while the
  acceptances wait under their own ceiling; or shorten the timeout the handler declares. The
  governor then shows the two apart: live calls against `MaxInFlight`, and the acceptances with
  everything in flight against `MaxAwaitingAck`.
- `goldpath_campaign_awaiting_ack` flat at `MaxAwaitingAck` and nothing releasing: the
  acknowledgement ceiling is holding, by design (`goldpath_campaign_binding_constraint` reads
  `awaiting_ack`). The target system is answering more slowly than
  it accepts. Raise the ceiling only if it can carry that many open requests; otherwise wait for
  the callbacks or their deadlines. The gauge is the row's running count, re-counted from the items
  at each leadership slice, and held inside [0, in flight].
- Nothing releasing while `goldpath_campaign_awaiting_ack` sits **below** `MaxAwaitingAck`: read
  `goldpath_campaign_in_flight` too. The acknowledgement room is `MaxAwaitingAck − in flight`, so
  retries waiting and live calls count against it as well; with `in_flight` at the ceiling the
  pacer is holding by design.

## 9. Orphaned releases being published again (R2.6)

- `goldpath_campaign_orphans_rereleased_total` climbing with no pause or resume in the audit
  trail — consumers are refusing claims or the broker is losing messages: a half-stopped
  host whose consumers still hold prefetched messages, a purged queue, a consumer fleet
  scaled to zero. The sweep keeps the campaign moving under its own allowance; the number
  says a host needs looking at.
- After a resume the counter jumps once by design: every Released row is marked due so the
  messages consumers refused during the pause come back on the next tick.

## 10. Rotating a callback secret (R2.8)

The secret is per campaign type and comes from configuration. Rotation never drops a
callback, because for its duration two secrets verify:

1. Generate the next secret (`openssl rand -base64 32`) and store it beside the current one.
2. Deploy with `.SignedCallbacks(next, previousSecret: current)` — both verify.
3. Move the target system to `next`. Watch `goldpath_campaign_callbacks_rejected_total`: it
   must stay flat.
4. Deploy with `.SignedCallbacks(next)` — the old secret stops verifying.

For a LEAKED secret, skip the overlap: deploy `.SignedCallbacks(next)` alone and move the
target system to it at once. Callbacks still signed with the leaked secret are `401` from
that deploy on, and the items they would have settled time out into the ladder rather than
settle on a forged word.

## 11. Moving a scheduled start (R3.1)

- `GET /{id}` — `startAt` is the instant in UTC; the policy's `timeZoneId` is how to read it.
  Convert the wall-clock time you were given in that zone yourself: on a DST Sunday, 02:30 in
  Europe/Berlin does not exist in spring and happens twice in autumn, so ask which one is meant.
- `POST /{id}/throttle {"startAt": "2026-11-09T07:00:00Z"}` moves it; `{"clearStartAt": true}`
  starts the campaign as soon as its snapshot is ready (a `Ready` one on the next tick). The
  old → new policy lands in `LastVerb` and the audit trail with your name on it.
- Refused "has already started": the campaign is `Running` or released something. A start
  cannot be taken back; pause it, or lower its `tps`.
- Refused "after the end date": the start would fall after `endDate`'s local day, so the
  campaign would expire before it started. Move the end date in the same or an earlier call.
- A start in the past means now. The start itself is audited `start` with the actor `system`.

## 12. A throttle refused as stale (R3.5)

- The refusal reads "The policy of '…' changed since you read it (version *n*, by *actor* at
  *time*; you read version *m*) — re-read and retry". Somebody else's throttle landed between
  your read and your write; yours was NOT applied, and the refusal is in the audit trail as
  `throttle-refused` with both versions.
- `GET /{id}` again, look at what the other operator set (`lastVerb`, or the audit's newest
  `throttle`), decide whether your change still applies on top of theirs, and send it with the
  version you just read.
- A throttle sent without a version is never refused this way: the last writer wins, and the
  version still moves once per applied throttle. A race with the pacer or a pause is not a policy
  change, so it is re-read and applied; only a race into a terminal state is refused.

## 13. ORA-01795 on an Oracle campaign database

- **The symptom:** the pacer's log or a flush fails with `ORA-01795: maximum number of expressions in a list is
  1000`. You raised `ReleaseBatchSize` past 1,000 on a build without `ChunkedContains`.
- **Why:** three lists the engine sends to the database are bounded only by `ReleaseBatchSize`: the ripe
  retries, the orphaned releases and the settled outcomes. Oracle refuses an `IN` list longer than 1,000.
- **The fix:** upgrade to a build whose engine filters those lists through `GoldpathQueryableExtensions.ChunkedContains`
  (RFC goldpath-oracle §2.5). It splits a list above 1,000 into OR-joined chunks on Oracle and changes nothing
  elsewhere. Until then, keep `ReleaseBatchSize` at 1,000 or below.
- **Measured:** the Oracle EF provider pinned with this build (10.23.26301) already splits a parameterised list
  the same way. On that provider, a 5,000-item batch also passes without the helper (#408). The helper is the guarantee
  for every provider build, not only the one measured.

## 14. The pacer stopped ticking

- `GoldpathCampaignLeaderStalled` reads `time() - max by (job) (goldpath_campaign_leader_last_tick_seconds)`:
  the NEWEST tick of any process of that application. A leader ticks every `LeaderTick` (250 ms) and
  leadership hands over in under a second, so a minute of silence is a pacer that is not running —
  nothing releases, and neither the ack sweep nor the stale-claim sweep runs.
- Nothing is lost while it is down: the watermarks and the items are durable, and the next leader
  resumes from the row. What waits is the release, and acknowledgements pass their deadline
  unswept until a leader sweeps them.
- Check, in order:
  - **Is the scrape healthy?** `up` for the collector (or the application) Prometheus scrapes. A
    tick is judged by the last value Prometheus received, so a scrape that stops for a minute ages
    it and fires this alert with the pacer working; the release rate on the dashboard says which.
  - **Is any host up?** The application's `up` series, or its hosts. A fleet that is gone entirely stops exporting the
    series; once it expires `GoldpathCampaignNoLeader` fires instead (it is global — while any
    application still exports a tick it cannot fire, so the `up` alert is the per-application one).
  - **Is the pacer run firing?** The goldpath-jobs dashboard: the campaign pacer is a Jobs run on a
    ~1-minute cron (`AddGoldpathCampaignJobs`). No run starting means the scheduler is not running
    on any host; a run failing at once is in its error.
  - **Is the database reachable?** Every tick reads the workable campaigns; a tick blocked on the
    database is a tick that never ends.
- The alert resolves on the first tick after recovery. Then read item 1: the release rate climbs
  back to the configured TPS within a tick or two, and no bucket bursts — it never holds more than
  one tick's refill.

## 15. Changing a target-system ceiling during an incident (R3.2)

- **When:** a target system several campaign types call (a device core, a gateway) is struggling, and every
  campaign that calls it must slow down at once. One campaign's `tps` (item 3) slows only that campaign; the
  target system's ceiling is shared by every campaign of every type that names it.
- `GET /ceilings` — the global row (`name` `*`) and every declared target system: `maxTps` is what the pacer
  binds now, `codeMaxTps` what code seeds, `types` the types it binds, and `updatedBy` who moved it last
  (`system` is the leader's seed).
- `POST /ceilings/target-systems/{name}/throttle {"maxTps": <lower>}` — the pacer reads the rows every tick, so
  the new ceiling binds every tick that starts after the change commits (measured on a real broker: one leader
  tick, S-FLEET-03 extended), with no restart. Releases already on the wire drain.
- The change is audited: `GET /ceilings/audit` lists `ceiling` rows with your name and `MaxTps old -> new`.
- The operator's value **stands across deploys**: a release that changes the code value does not move a row an
  operator moved, and each such release logs a warning naming both values. To hand the row back to code, set it
  to `codeMaxTps` — the value code seeds now, even if code changed while you held the row; the next release that
  changes the code value moves it again. Any other value you set stays yours, including one equal to an older
  code value.
- Refusals, in the server's words: an undeclared name (the refusal names the declared ones; a name differing
  only in case is another name); `clearMaxTps` on a target system (a system without a ceiling is a typo, so
  set a high number instead); a value below 1 (to stop releases altogether, pause the campaigns).
- `POST /ceilings/global/throttle {"maxTps": n}` or `{"clearMaxTps": true}` moves or switches off the global
  ceiling the same way. It is platform protection over every campaign, not one system's.
- A viewer (`goldpath-ops-read`) reads the ceilings and their audit; changing one needs `goldpath-ops`.

## 16. A campaign suspended by its failure ratio (R3.6)

- **When:** `State=Suspended`, `GoldpathCampaignSuspended` paging, the governor showing a danger banner. The
  campaign's failure ratio crossed `suspendOnFailureRatio` over at least `suspendMinSample` outcomes, so the
  pacer stopped it within one leader tick of the flush that crossed (S-OPS-03, measured on a real broker). It
  claims nothing and releases nothing; the calls already in flight drain, and their retries wait on the ladder.
  `Suspended` is not `Paused`: nobody pressed a button, the system did.
- **Read the reason.** `GET /{id}` → `suspendedReason`, the governor's banner, and the `suspend` row by `system` in
  `GET /{id}/audit` all say the same thing: the ratio, the window it was measured over, its start, and the most
  frequent error code in a sample of the window's failures, e.g. *failure ratio 0.52 ≥ 0.3 over 400 outcomes
  since 2026-11-02T07:42:05Z (minimum sample 100); most frequent code TIMEOUT (61%)*. `failureRatioNow` is the
  current window's ratio. `GET /{id}/outcomes` splits every failure by code (item 5).
- **Check the target system.** The code says where to look: `TIMEOUT` and `ACK_TIMEOUT` are a system that is
  slow or not answering, a `503`-shaped code is one refusing load, a single code on a single family of targets
  is poisoned data (item 5), not an outage. Do not resume into a system that is still failing: the window
  restarts on resume and the campaign suspends again after the next minimum sample.
- **Lower the rate if it needs it.** `POST /{id}/throttle {"tps": <lower>}` is accepted while suspended (item 3),
  and so is the suspension policy itself: `suspendOnFailureRatio`, `suspendWindow`, `suspendMinSample`, or
  `{"clearSuspendOnFailureRatio": true}` to switch auto-suspend off for this campaign. Several campaigns of one
  target system: lower its shared ceiling instead (item 15).
- **Resume.** `POST /{id}/resume` (the governor's *resume*): it clears the reason and restarts the window, so the
  failures that suspended the campaign cannot suspend it again, and the waiting retries come back on their
  ladder. `pause` is refused in words ("is already stopped — the pacer suspended it (…). Resume it, or abort
  it."). There is no automatic resume.
- **Or abort.** `POST /{id}/abort {"reason": ...}` when the target system will not recover in the campaign's
  window (item 6).
- The suspension and your resume are both on the audit trail, with the actor; the alert resolves an hour after
  the last suspension.
