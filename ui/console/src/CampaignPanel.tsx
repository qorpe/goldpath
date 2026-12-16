import { Pause, Play, RefreshCw, Square } from "lucide-react";
import { useCallback, useEffect, useState } from "react";
import { Banner, Checkbox, DensityToggle, DetailSection, FacetFilter, IconAction, KeyValueRows, KeysetTable, Sheet, StateBadge, VerbButton, humanizeSeconds } from "@qorpe/ui";
import type { StatusTone, VerbOutcome } from "@qorpe/ui";
import type {
  AdminClient,
  CampaignAuditEntry,
  CampaignCeilingInfo,
  CampaignFailedItem,
  CampaignInfo,
  CampaignThrottle,
} from "./adminClient";

export interface CampaignPanelProps {
  client: AdminClient;
}

/** The verb envelope, adapted to the kit's outcome type — refusals stay data. */
async function asOutcome(call: Promise<{ ok: boolean; message: string }>): Promise<VerbOutcome> {
  const result = await call;
  return result.ok ? { kind: "ok", message: result.message } : { kind: "refused", message: result.message };
}

/**
 * The pacer's state machine, in its own order (R3.1: a finished snapshot waits in Ready until its start; R3.6: a
 * failing target system moves a running campaign to Suspended, beside the operator's Paused).
 */
const STATES = ["Created", "Enumerating", "Ready", "Running", "Paused", "Suspended", "Completed", "CompletedWithFailures", "Aborted", "ExpiredIncomplete"] as const;

/** Only a live campaign can be paused, resumed or aborted; the rest already ended. */
const LIVE = new Set(["Created", "Enumerating", "Ready", "Running"]);

/** R3.6: the kit's tone map predates Suspended; the pacer stopping a campaign on failures is a danger, not a pause. */
const STATE_TONES: Record<string, StatusTone> = { Suspended: "danger" };

/** Stopped and waiting for the operator: resume or abort. Paused by an operator, Suspended by the pacer (R3.6). */
const STOPPED = new Set(["Paused", "Suspended"]);

/**
 * The throttle reaches every campaign that has not ended. The form is offered while it is live, and while the pacer
 * holds it Suspended (R3.6), so an operator can lower the rate or change the suspension policy before resuming.
 */
const THROTTLEABLE = new Set([...LIVE, "Suspended"]);

/** A scheduled start moves only before the campaign starts; the server refuses it after. */
const BEFORE_START = new Set(["Created", "Enumerating", "Ready"]);

/** The wall clock an instant shows in a time zone, read back as if it were UTC (milliseconds). */
function wallClock(instant: number, timeZone: string): number {
  const parts = new Intl.DateTimeFormat("en-US", {
    timeZone,
    hourCycle: "h23",
    year: "numeric",
    month: "2-digit",
    day: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
    second: "2-digit",
  }).formatToParts(new Date(instant));
  const part = (type: string) => Number(parts.find((p) => p.type === type)?.value);
  return utcMillis(part("year"), part("month"), part("day"), part("hour"), part("minute"), part("second"));
}

/** Date.UTC without its 0–99 → 1900–1999 year mapping. Fields out of range roll over, as Date.UTC's do. */
function utcMillis(year: number, month: number, day: number, hour: number, minute: number, second = 0): number {
  const date = new Date(0);
  date.setUTCFullYear(year, month - 1, day);
  date.setUTCHours(hour, minute, second, 0);
  return date.getTime();
}

/** "+03:00" for an offset in milliseconds. */
function offsetLabel(offset: number): string {
  const minutes = Math.round(offset / 60_000);
  const sign = minutes < 0 ? "-" : "+";
  const abs = Math.abs(minutes);
  return `UTC${sign}${String(Math.floor(abs / 60)).padStart(2, "0")}:${String(abs % 60).padStart(2, "0")}`;
}

/** One instant a local start can mean, with the offset the zone has then. */
export interface StartInstant {
  utc: string;
  offset: string;
}

/**
 * What a local wall time ("2026-10-25T02:30") means in a time zone. Exactly one instant, usually. None in the
 * spring-forward gap — the clocks skip that hour, so the time does not exist — and two in the repeated hour after
 * a fall-back, where the operator must say which one they mean. An unknown zone is refused.
 */
export type StartResolution =
  | { kind: "ok"; instant: StartInstant }
  | { kind: "gap" }
  | { kind: "ambiguous"; earlier: StartInstant; later: StartInstant }
  | { kind: "invalid" };

export function resolveStart(local: string, timeZone: string): StartResolution {
  const match = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})$/.exec(local);
  if (!match) return { kind: "invalid" };
  const [year, month, day, hour, minute] = match.slice(1).map(Number);
  const naive = utcMillis(year, month, day, hour, minute);
  // A calendar that rolled over (2026-02-30, 24:00, month 13) is not the time the operator wrote.
  const date = new Date(naive);
  if (date.getUTCFullYear() !== year || date.getUTCMonth() !== month - 1 || date.getUTCDate() !== day || date.getUTCHours() !== hour) {
    return { kind: "invalid" };
  }
  try {
    // The zone's offsets either side of the wall time cover any transition near it.
    const offsets = new Set([naive - 86_400_000, naive, naive + 86_400_000].map((at) => wallClock(at, timeZone) - at));
    const instants = [...offsets]
      .map((offset) => ({ at: naive - offset, offset }))
      .filter(({ at }) => wallClock(at, timeZone) === naive)
      .sort((a, b) => a.at - b.at)
      .map(({ at, offset }) => ({ utc: new Date(at).toISOString(), offset: offsetLabel(offset) }));
    if (instants.length === 0) return { kind: "gap" };
    if (instants.length === 1) return { kind: "ok", instant: instants[0] };
    return { kind: "ambiguous", earlier: instants[0], later: instants[instants.length - 1] };
  } catch {
    return { kind: "invalid" };
  }
}

/**
 * Whether this browser can read the zone. The server accepts what .NET does, which on Linux with ICU includes
 * Windows ids ("Turkey Standard Time"); Intl reads IANA ids only.
 */
export function zoneReadable(timeZone: string): boolean {
  try {
    new Intl.DateTimeFormat("en-US", { timeZone });
    return true;
  } catch {
    return false;
  }
}

/** An instant as the policy time zone shows it: "2026-11-02 09:00". */
export function formatInZone(instant: string, timeZone: string): string {
  try {
    return new Date(wallClock(Date.parse(instant), timeZone)).toISOString().slice(0, 16).replace("T", " ");
  } catch {
    return instant;   // an unknown zone: the instant itself, never a guess
  }
}

/** The throttle form's raw text; empty means "leave this as it is" (the patch's null). */
interface ThrottleDraft {
  tps: string;
  dailyQuota: string;
  maxInFlight: string;
  windowStart: string;
  windowEnd: string;
  timeZoneId: string;
  clearDailyQuota: boolean;
  clearWindow: boolean;
  excludedDays: string[];
  endDate: string;
  maxAttempts: string;
  clearExcludedDays: boolean;
  clearEndDate: boolean;
  priority: string;
  /** R3.1: the new start as a wall time in the policy time zone ("2026-11-02T09:00"). */
  startLocal: string;
  /** Which of the two instants a repeated-hour start means; empty until the operator says. */
  startChoice: "" | "earlier" | "later";
  clearStartAt: boolean;
  /** R3.4: the acknowledgement ceiling; empty keeps it. */
  maxAwaitingAck: string;
  clearMaxAwaitingAck: boolean;
  /** R3.6: the failure ratio that suspends the campaign, in (0, 1]; empty keeps it. */
  suspendOnFailureRatio: string;
  clearSuspendOnFailureRatio: boolean;
  /** R3.6: the window and the minimum sample, in outcomes; empty keeps each. */
  suspendWindow: string;
  suspendMinSample: string;
}

const EMPTY_DRAFT: ThrottleDraft = {
  tps: "",
  dailyQuota: "",
  maxInFlight: "",
  windowStart: "",
  windowEnd: "",
  timeZoneId: "",
  clearDailyQuota: false,
  clearWindow: false,
  excludedDays: [],
  endDate: "",
  maxAttempts: "",
  clearExcludedDays: false,
  clearEndDate: false,
  priority: "",
  startLocal: "",
  startChoice: "",
  clearStartAt: false,
  maxAwaitingAck: "",
  clearMaxAwaitingAck: false,
  suspendOnFailureRatio: "",
  clearSuspendOnFailureRatio: false,
  suspendWindow: "",
  suspendMinSample: "",
};

/**
 * Turns the draft into the contract's patch: an untouched field is simply ABSENT, so the
 * server keeps its current value. Clearing is explicit on purpose — "no daily quota"
 * cannot be expressed by leaving a box empty.
 */
export function toThrottle(draft: ThrottleDraft, timeZone = "UTC"): CampaignThrottle {
  const patch: CampaignThrottle = {};
  const number = (raw: string) => (raw.trim() === "" ? undefined : Number(raw));
  const text = (raw: string) => (raw.trim() === "" ? undefined : raw.trim());
  if (number(draft.tps) !== undefined) patch.tps = number(draft.tps);
  if (number(draft.dailyQuota) !== undefined) patch.dailyQuota = number(draft.dailyQuota);
  if (number(draft.maxInFlight) !== undefined) patch.maxInFlight = number(draft.maxInFlight);
  if (text(draft.windowStart)) patch.windowStart = text(draft.windowStart);
  if (text(draft.windowEnd)) patch.windowEnd = text(draft.windowEnd);
  if (text(draft.timeZoneId)) patch.timeZoneId = text(draft.timeZoneId);
  if (draft.clearDailyQuota) patch.clearDailyQuota = true;
  if (draft.clearWindow) patch.clearWindow = true;
  if (draft.excludedDays.length > 0) patch.excludedDays = draft.excludedDays;
  if (text(draft.endDate)) patch.endDate = text(draft.endDate);
  if (number(draft.maxAttempts) !== undefined) patch.maxAttempts = number(draft.maxAttempts);
  if (draft.clearExcludedDays) patch.clearExcludedDays = true;
  if (draft.clearEndDate) patch.clearEndDate = true;
  if (text(draft.priority)) patch.priority = text(draft.priority) as CampaignThrottle["priority"];
  if (draft.clearStartAt) patch.clearStartAt = true;
  // A clear wins on the server, so a typed ceiling beside it is not sent: the confirm line names only what happens.
  if (draft.clearMaxAwaitingAck) patch.clearMaxAwaitingAck = true;
  else if (number(draft.maxAwaitingAck) !== undefined) patch.maxAwaitingAck = number(draft.maxAwaitingAck);
  // R3.6: the same rule — the server applies the clear when both arrive, so only the clear is sent.
  if (draft.clearSuspendOnFailureRatio) patch.clearSuspendOnFailureRatio = true;
  else if (number(draft.suspendOnFailureRatio) !== undefined) patch.suspendOnFailureRatio = number(draft.suspendOnFailureRatio);
  if (number(draft.suspendWindow) !== undefined) patch.suspendWindow = number(draft.suspendWindow);
  if (number(draft.suspendMinSample) !== undefined) patch.suspendMinSample = number(draft.suspendMinSample);
  // A start goes into the patch only once it names exactly one instant (startProblem says why it does not).
  if (text(draft.startLocal) && !draft.clearStartAt) {
    const start = resolveStart(draft.startLocal, text(draft.timeZoneId) ?? timeZone);
    if (start.kind === "ok") patch.startAt = start.instant.utc;
    if (start.kind === "ambiguous" && draft.startChoice) patch.startAt = start[draft.startChoice].utc;
  }
  return patch;
}

/** Why the draft's start cannot be sent yet, in the operator's terms; null when it can (or there is none). */
export function startProblem(draft: ThrottleDraft, timeZone: string): string | null {
  if (!draft.startLocal.trim() || draft.clearStartAt) return null;
  const zone = draft.timeZoneId.trim() || timeZone;
  const start = resolveStart(draft.startLocal, zone);
  const [date, time] = draft.startLocal.split("T");
  if (!zoneReadable(zone)) {
    return `The console reads IANA time zone ids; '${zone}' is not one. Set an IANA zone (e.g. Europe/Istanbul) in this same patch.`;
  }
  if (start.kind === "gap") return `${time} on ${date} does not exist in ${zone}: the clocks skip that hour. Choose another time.`;
  if (start.kind === "invalid") return `${draft.startLocal} cannot be read in ${zone}.`;
  if (start.kind === "ambiguous" && !draft.startChoice) return `${time} on ${date} happens twice in ${zone}: say which one.`;
  return null;
}

/**
 * Why the draft's suspension policy cannot be sent, in the throttle's own terms; null when it can (or it is untouched).
 * Fail-closed: a box that does not read as a number is named here, never sent as a JSON null that the server would
 * read as "keep". The window and the sample are judged together, each taken from the draft or else from the campaign,
 * because the server refuses a sample larger than its window.
 */
export function suspendProblem(draft: ThrottleDraft, current: { suspendWindow?: number; suspendMinSample?: number }): string | null {
  const ratio = draft.suspendOnFailureRatio.trim();
  if (ratio !== "" && !draft.clearSuspendOnFailureRatio) {
    const value = /^(0|[1-9][0-9]*)?(\.[0-9]+)?$/.test(ratio) && ratio !== "." ? Number(ratio) : Number.NaN;
    if (!(value > 0 && value <= 1)) {
      return `The failure ratio '${ratio}' is not a number in (0, 1] — 0.3 suspends the campaign when three outcomes in ten fail.`;
    }
  }

  const whole = (raw: string, label: string) => {
    const text = raw.trim();
    if (text === "") return { value: undefined, problem: null };
    const value = /^[0-9]+$/.test(text) ? Number(text) : Number.NaN;
    return value >= 1 && value <= 2_147_483_647
      ? { value, problem: null }
      : { value: undefined, problem: `The ${label} '${text}' is not a whole number of at least 1.` };
  };
  const window = whole(draft.suspendWindow, "suspend window");
  if (window.problem) return window.problem;
  const sample = whole(draft.suspendMinSample, "minimum sample");
  if (sample.problem) return sample.problem;
  if (window.value === undefined && sample.value === undefined) return null;

  const effectiveWindow = window.value ?? current.suspendWindow;
  const effectiveSample = sample.value ?? current.suspendMinSample;
  return effectiveWindow !== undefined && effectiveSample !== undefined && effectiveSample > effectiveWindow
    ? `The minimum sample ${effectiveSample} is larger than the window ${effectiveWindow} — the window would restart before it could ever suspend. Lower the sample or widen the window.`
    : null;
}

/** R3.6: the suspension policy in words; null on a server that predates it. */
export function suspendPolicy(c: CampaignInfo): string | null {
  if (c.suspendWindow === undefined) return null;
  if (c.suspendOnFailureRatio == null) return `off (failures are counted over a window of ${c.suspendWindow} outcomes, but never suspend)`;
  return `at a failure ratio of ${c.suspendOnFailureRatio} or more, over a window of ${c.suspendWindow} outcomes once it holds ${c.suspendMinSample ?? "?"}`;
}

/** R3.6: the current window's failure ratio in words; null on a server that predates it. */
export function failureRatioNow(c: CampaignInfo): string | null {
  if (c.suspendWindow === undefined) return null;
  if (c.failureRatioNow == null) return "no outcome in the current window yet";
  const percent = `${(c.failureRatioNow * 100).toFixed(1)}%`;
  return c.suspendOnFailureRatio == null
    ? `${percent} of the current window's outcomes failed`
    : `${percent} of the current window's outcomes failed · suspends at ${(c.suspendOnFailureRatio * 100).toFixed(1)}%`;
}

/**
 * R3.4: the in-flight rows. Without `maxAwaitingAck` an acceptance holds an in-flight slot (R2's rule), so one row
 * says so. With it, `maxInFlight` caps the live calls (everything in flight but the acceptances) and
 * `maxAwaitingAck` caps everything in flight, the acceptances included: each row names its own ceiling.
 */
export function inFlightRows(c: CampaignInfo): { key: string; value: string }[] {
  const acks = c.awaitingAck ?? 0;
  if (c.maxAwaitingAck == null) {
    return [
      { key: "In flight", value: `${c.inFlight} of ${c.maxInFlight} allowed` },
      ...(c.awaitingAck === undefined
        ? []
        : [{ key: "Awaiting acknowledgement", value: `${acks} — each holds an in-flight slot (no acknowledgement ceiling)` }]),
    ];
  }
  return [
    { key: "Live calls", value: `${c.inFlight - acks} of ${c.maxInFlight} allowed` },
    { key: "Awaiting acknowledgement", value: `${acks} · ${c.inFlight} in flight of ${c.maxAwaitingAck} allowed` },
  ];
}

/** The confirm line: what the operator is actually about to change, field by field. */
export function describeThrottle(patch: CampaignThrottle, timeZone = "UTC"): string {
  const parts: string[] = [];
  if (patch.tps !== undefined) parts.push(`${patch.tps} tps`);
  if (patch.dailyQuota !== undefined) parts.push(`daily quota ${patch.dailyQuota}`);
  if (patch.maxInFlight !== undefined) parts.push(`max in-flight ${patch.maxInFlight}`);
  if (patch.windowStart || patch.windowEnd) parts.push(`window ${patch.windowStart ?? "…"}–${patch.windowEnd ?? "…"}`);
  if (patch.timeZoneId) parts.push(`time zone ${patch.timeZoneId}`);
  if (patch.clearDailyQuota) parts.push("no daily quota");
  if (patch.clearWindow) parts.push("no window (release around the clock)");
  if (patch.excludedDays) parts.push(`excluded days ${patch.excludedDays.join("+")}`);
  if (patch.endDate) parts.push(`end date ${patch.endDate}`);
  if (patch.maxAttempts !== undefined) parts.push(`${patch.maxAttempts} attempts per item`);
  if (patch.clearExcludedDays) parts.push("no excluded days");
  if (patch.clearEndDate) parts.push("no end date");
  if (patch.priority) parts.push(`priority ${patch.priority}`);
  if (patch.startAt) parts.push(`start ${formatInZone(patch.startAt, patch.timeZoneId ?? timeZone)} ${patch.timeZoneId ?? timeZone} (${patch.startAt})`);
  if (patch.clearStartAt) parts.push("no scheduled start (it starts as soon as it is ready)");
  if (patch.maxAwaitingAck !== undefined) parts.push(`max awaiting acknowledgement ${patch.maxAwaitingAck}`);
  if (patch.clearMaxAwaitingAck) parts.push("no acknowledgement ceiling (an acceptance holds an in-flight slot)");
  if (patch.suspendOnFailureRatio !== undefined) parts.push(`suspend at failure ratio ${patch.suspendOnFailureRatio} (the window restarts if it was off)`);
  if (patch.clearSuspendOnFailureRatio) parts.push("no auto-suspend");
  if (patch.suspendWindow !== undefined) parts.push(`suspend window ${patch.suspendWindow} outcomes`);
  if (patch.suspendMinSample !== undefined) parts.push(`minimum sample ${patch.suspendMinSample} outcomes`);
  return parts.join(", ");
}

/** A positive whole number of releases per second, or null: the ceiling verb refuses anything else. */
export function toCeiling(raw: string): number | null {
  const text = raw.trim();
  if (!/^[0-9]+$/.test(text)) return null;
  const value = Number(text);
  return value >= 1 && value <= 2_147_483_647 ? value : null;
}

/** The ceiling's last change in words; the leader's seed before it has written the row. */
export function ceilingProvenance(ceiling: CampaignCeilingInfo): string {
  if (ceiling.updatedAt.startsWith("0001-01-01")) return "the code value — the leader has not written its row yet";
  return ceiling.updatedBy === "system" ? `seeded from code at ${ceiling.updatedAt}` : `${ceiling.updatedAt} by ${ceiling.updatedBy}`;
}

/**
 * The campaign governor (console RFC §3): the pacer's numbers, the policy in force, and
 * the live verbs — pause, resume, abort, and a throttle that takes effect on the next
 * tick. Item REPLAY is deliberately absent: repair has ONE home, the run console.
 */
export function CampaignPanel({ client }: CampaignPanelProps) {
  const [states, setStates] = useState<string[]>([]);
  const [selectedId, setSelectedId] = useState<string | null>(null);
  const [selected, setSelected] = useState<CampaignInfo | null>(null);
  const [failures, setFailures] = useState<CampaignFailedItem[]>([]);
  const [audit, setAudit] = useState<CampaignAuditEntry[]>([]);
  const [draft, setDraft] = useState<ThrottleDraft>(EMPTY_DRAFT);
  // R3.2: the target system's shared ceiling that binds the open campaign, and the operator's new value for it.
  const [ceiling, setCeiling] = useState<CampaignCeilingInfo | null>(null);
  const [ceilingDraft, setCeilingDraft] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [ready, setReady] = useState(false);
  const [refreshToken, setRefreshToken] = useState(0);
  // The verb outcome lives HERE: pausing or aborting moves the campaign out of the live
  // set, so the buttons — and any message inside them — unmount on the refresh.
  const [outcome, setOutcome] = useState<VerbOutcome | null>(null);

  const refresh = () => setRefreshToken((token) => token + 1);
  const settle = (result: VerbOutcome) => {
    setOutcome(result);
    refresh();
  };

  const loadCampaigns = useCallback(
    async (_cursor: string | null, take: number) => {
      // Take-bounded, not cursor-paged (frozen contract): one page, honestly ended.
      const campaigns = await client.campaigns({ state: states.length > 0 ? states : undefined, take });
      setReady(true);
      return { items: campaigns, nextCursor: null };
    },
    [client, states, refreshToken],
  );

  useEffect(() => {
    setOutcome(null);   // a verb's answer belongs to the campaign it was aimed at
    setDraft(EMPTY_DRAFT);
    setCeilingDraft("");
  }, [selectedId]);

  // The open campaign RE-FETCHES on refresh instead of closing — a governor watches
  // numbers move, and the panel carries the outcome strip.
  useEffect(() => {
    if (!selectedId) {
      setSelected(null);
      setFailures([]);
      setAudit([]);
      return;
    }

    let live = true;
    Promise.all([client.campaign(selectedId), client.campaignFailures(selectedId), client.campaignAudit(selectedId)])
      .then(([info, failed, entries]) => {
        if (!live) return;
        setSelected(info);
        setFailures(failed);
        setAudit(entries);
      })
      .catch(() => live && setError(`campaign ${selectedId} could not be opened`));
    return () => {
      live = false;
    };
  }, [client, selectedId, refreshToken]);

  // R3.2: a campaign whose type names a target system is bound by that system's shared ceiling. A server that
  // cannot answer the ceilings route (an older train) leaves the section saying so, never a wrong number.
  const system = selected?.targetSystem ?? null;
  useEffect(() => {
    if (!system) {
      setCeiling(null);
      return;
    }

    let live = true;
    client
      .campaignCeilings()
      .then((ceilings) => live && setCeiling(ceilings.find((c) => c.kind === "TargetSystem" && c.name === system) ?? null))
      .catch(() => live && setCeiling(null));
    return () => {
      live = false;
    };
  }, [client, system, refreshToken]);
  const newCeiling = toCeiling(ceilingDraft);

  const zone = selected?.timeZoneId ?? "UTC";
  // Once a refresh shows the campaign started, a start still in the draft is ignored: the server would refuse it.
  const sendable = selected && BEFORE_START.has(selected.state) ? draft : { ...draft, startLocal: "", startChoice: "" as const, clearStartAt: false };
  const patch = toThrottle(sendable, zone);
  const problem = startProblem(sendable, zone) ?? (selected ? suspendProblem(sendable, selected) : null);
  const patched = Object.keys(patch).length > 0 && problem === null;
  const ambiguous = sendable.startLocal && !sendable.clearStartAt ? resolveStart(sendable.startLocal, sendable.timeZoneId.trim() || zone) : null;

  return (
    <div data-testid="campaign-panel" className="space-y-6">
      {error && <Banner tone="danger">{error}</Banner>}

      <section>
        <h2 className="section-title">Campaigns</h2>


        <KeysetTable<CampaignInfo>
          toolbar={<>
          
          {/* Truly multi since contract R3: values OR within the facet, on the server. */}
          <FacetFilter
            label="State"
            options={STATES.map((option) => ({ value: option }))}
            selected={new Set(states)}
            onToggle={(value) => {
              setStates((current) => (current.includes(value) ? current.filter((v) => v !== value) : [...current, value]));
              setSelectedId(null);
            }}
            onClear={() => {
              setStates([]);
              setSelectedId(null);
            }}
          />
          {/*
            A governor watches numbers that move under it: without a re-read the table
            and the open campaign drift apart until a verb happens to refresh them.
          */}
          <span className="ml-auto flex items-center gap-2">
            <IconAction icon={<RefreshCw />} label="Refresh" onClick={refresh} />
            <DensityToggle />
          </span>
        </>}
          columns={[
            {
              header: "Campaign",
              cell: (campaign) => (
                <button className="text-xs underline-offset-2 hover:underline" onClick={() => setSelectedId(campaign.id)}>
                  {campaign.name}
                </button>
              ),
            },
            { header: "Type", cell: (campaign) => campaign.type },
            { header: "State", cell: (campaign) => <StateBadge state={campaign.state} extra={STATE_TONES} /> },
            { header: "Released", align: "right", cell: (campaign) => campaign.releasedThrough },
            { header: "Remaining", align: "right", cell: (campaign) => campaign.remaining },
            { header: "Failed", align: "right", cell: (campaign) => campaign.failedCount },
            { header: "tps", align: "right", cell: (campaign) => campaign.tps },
          ]}
          loadPage={loadCampaigns}
          rowKey={(campaign) => campaign.id}
          emptyMessage={ready ? "No campaigns in this state." : "Loading campaigns…"}
        />
      </section>

      {/* The governor opens in the right Sheet (§8.14) — the inline-below card retires. */}
      <Sheet
        open={selected !== null}
        onOpenChange={(open) => {
          if (!open) setSelectedId(null);
        }}
        title={selected ? `${selected.name} · ${selected.type}` : ""}
        description={selected ? "Release policy, progress, failures, and the audit trail." : undefined}
      >
      {selected && (
        <section data-testid="campaign-detail">
          <div className="mb-3 flex flex-wrap items-center gap-3">
            <StateBadge state={selected.state} extra={STATE_TONES} />
            {/* The governor watches numbers that MOVE — and the list's refresh sits
                behind this modal sheet, so the sheet carries its own. */}
            <IconAction icon={<RefreshCw />} label="Refresh" onClick={refresh} />
            {!selected.windowOpenNow && (LIVE.has(selected.state) || STOPPED.has(selected.state)) && (
              // Nothing is wrong — the policy simply says "not now".
              <span className="text-xs text-warning">outside the release window</span>
            )}
            {LIVE.has(selected.state) && (
              <span className="ml-auto flex flex-wrap gap-2">
                <VerbButton
                  label="pause"
                  icon={<Pause />}
                  iconOnly
                  confirm={`Pause ${selected.name}? In-flight items drain; nothing new is released.`}
                  execute={() => asOutcome(client.pauseCampaign(selected.id))}
                  onDone={settle}
                  quiet
                />
                <VerbButton
                  label="abort"
                  icon={<Square />}
                  iconOnly
                  confirm={`Abort ${selected.name}? The ${selected.remaining} remaining items are stamped Aborted — this cannot be undone.`}
                  note={{ label: "reason (required)", required: true }}
                  execute={(reason) => asOutcome(client.abortCampaign(selected.id, reason ?? ""))}
                  onDone={settle}
                  quiet
                  destructive
                />
              </span>
            )}
            {STOPPED.has(selected.state) && (
              <span className="ml-auto flex flex-wrap gap-2">
                <VerbButton
                  label="resume"
                  icon={<Play />}
                  iconOnly
                  confirm={
                    selected.state === "Suspended"
                      ? `Resume ${selected.name}? The failure-ratio window restarts, so the failures that suspended it cannot suspend it again; release continues under the policy below.`
                      : `Resume ${selected.name}? Release continues under the policy below.`
                  }
                  execute={() => asOutcome(client.resumeCampaign(selected.id))}
                  onDone={settle}
                  quiet
                />
                <VerbButton
                  label="abort"
                  confirm={`Abort ${selected.name}? The ${selected.remaining} remaining items are stamped Aborted — this cannot be undone.`}
                  note={{ label: "reason (required)", required: true }}
                  execute={(reason) => asOutcome(client.abortCampaign(selected.id, reason ?? ""))}
                  onDone={settle}
                  quiet
                  destructive
                />
              </span>
            )}
          </div>

          {outcome && outcome.kind !== "error" && (
            // The pacer's own words — a refusal here explains which state it is in.
            <Banner tone={outcome.kind === "ok" ? "success" : "danger"} live={outcome.kind === "ok" ? "status" : "alert"}>
              {outcome.message}
            </Banner>
          )}
          {outcome?.kind === "error" && (
            <Banner tone="warning">the verb did not reach the server — it may not have been applied</Banner>
          )}

          {selected.state === "Suspended" && (
            // The pacer stopped it, not an operator: say why, in the pacer's words, and what the operator does next.
            <div data-testid="campaign-suspended">
              <Banner tone="danger">
                Suspended by the pacer: {selected.suspendedReason ?? "the failure ratio crossed its threshold (no reason recorded)"}. Check the
                target system, lower the rate if it needs it, then resume — or abort.
              </Banner>
            </div>
          )}

          <DetailSection title="Progress">
            <KeyValueRows
              rows={[
                {
                  key: "Released",
                  value: (
                    <>
                      {selected.releasedThrough} of {selected.enumeratedThrough}
                      {!selected.enumerationComplete && <span className="text-faint"> (still enumerating)</span>}
                    </>
                  ),
                },
                {
                  key: "Succeeded / failed",
                  value: (
                    <>
                      {selected.succeededCount} /{" "}
                      <span className={selected.failedCount > 0 ? "text-danger" : undefined}>{selected.failedCount}</span>
                    </>
                  ),
                },
                ...inFlightRows(selected),
                ...(failureRatioNow(selected) === null ? [] : [{ key: "Failure ratio now", value: failureRatioNow(selected)! }]),
                {
                  key: "Remaining",
                  value: (
                    <>
                      {selected.remaining}
                      {selected.etaSecondsAtCurrentTps != null && (
                        // Honest label: the arithmetic at the CURRENT rate, not a promise.
                        <span className="text-faint"> · ~{humanizeSeconds(selected.etaSecondsAtCurrentTps)} at {selected.tps} tps</span>
                      )}
                    </>
                  ),
                },
              ]}
            />
          </DetailSection>

          <DetailSection title="Policy & provenance">
            <KeyValueRows
              rows={[
                { key: "Daily quota", value: selected.dailyQuota == null ? "none" : `${selected.releasedToday} of ${selected.dailyQuota} today` },
                { key: "Excluded days", value: selected.excludedDays.length === 0 ? "none" : selected.excludedDays.join(", ") },
                { key: "End date", value: selected.endDate ?? "open-ended" },
                { key: "Retry", value: selected.maxAttempts <= 1 ? "no auto-retry" : `${selected.maxAttempts} attempts per item (the configured ladder, then the repair queue)` },
                { key: "Priority", value: `${selected.priority} — its share of a contended ceiling (High 3 · Normal 2 · Low 1)` },
                ...(suspendPolicy(selected) === null ? [] : [{ key: "Auto-suspend", value: suspendPolicy(selected)! }]),
                {
                  key: "Window",
                  value: (
                    <>
                      {selected.windowStart && selected.windowEnd
                        ? `${selected.windowStart}–${selected.windowEnd} ${selected.timeZoneId}`
                        : "around the clock"}
                      {" · "}
                      {selected.windowOpenNow ? "open now" : "closed now"}
                    </>
                  ),
                },
                {
                  key: "Start",
                  value: !selected.startAt
                    ? "as soon as it is ready"
                    : zoneReadable(selected.timeZoneId)
                      ? `${formatInZone(selected.startAt, selected.timeZoneId)} ${selected.timeZoneId} (${selected.startAt})`
                      : selected.startAt,   // a zone this browser cannot read: the instant alone, never beside the zone
                },
                { key: "Created", value: `${selected.createdAt} by ${selected.createdBy}`, mono: true },
                { key: "Last verb", value: selected.lastVerb ?? "—" },
              ]}
            />
          </DetailSection>

          {selected.targetSystem && (
            <DetailSection title="Target-system ceiling">
              <KeyValueRows
                rows={[
                  { key: "Target system", value: selected.targetSystem, mono: true },
                  {
                    key: "Ceiling",
                    value: ceiling
                      ? `${ceiling.maxTps ?? "—"}/s, shared by ${ceiling.types.join(", ")} (code seeds ${ceiling.codeMaxTps ?? "—"}/s)`
                      : "not available from this server",
                  },
                  ...(ceiling ? [{ key: "Last changed", value: ceilingProvenance(ceiling) }] : []),
                ]}
              />
              {ceiling && (
                <div className="mt-2 flex flex-wrap items-end gap-3">
                  <label className="flex flex-col gap-1 text-xs text-muted-foreground">
                    new ceiling, releases per second <span className="text-faint">(binds every campaign of these types on the next pacer tick)</span>
                    <input
                      type="number"
                      min={1}
                      aria-label="target-system ceiling"
                      className="control w-28"
                      value={ceilingDraft}
                      onChange={(event) => setCeilingDraft(event.target.value)}
                    />
                  </label>
                  {ceilingDraft.trim() !== "" && newCeiling === null && (
                    <p role="alert" className="w-full text-xs text-danger">
                      A ceiling is a whole number of at least 1. To leave the system effectively open, set a high number.
                    </p>
                  )}
                  {newCeiling !== null && (
                    <VerbButton
                      label="set ceiling"
                      confirm={`Change ${selected.targetSystem}'s ceiling from ${ceiling.maxTps ?? "—"}/s to ${newCeiling}/s? It binds every campaign of ${ceiling.types.join(", ")}.`}
                      execute={() => asOutcome(client.throttleCampaignCeiling({ targetSystem: selected.targetSystem! }, { maxTps: newCeiling }))}
                      onDone={(result) => {
                        if (result.kind === "ok") setCeilingDraft("");
                        settle(result);
                      }}
                      quiet
                    />
                  )}
                </div>
              )}
            </DetailSection>
          )}

          {THROTTLEABLE.has(selected.state) && (
            <div className="row-card mt-4">
              <h3 className="control-label mb-2 block">
                Throttle — takes effect on the next pacer tick; an empty box keeps its current value
              </h3>
              <div className="flex flex-wrap items-end gap-3">
                {(
                  [
                    ["tps", "tps", selected.tps],
                    ["dailyQuota", "daily quota", selected.dailyQuota],
                    ["maxInFlight", "max in-flight", selected.maxInFlight],
                    ["maxAttempts", "max attempts", selected.maxAttempts],
                    ["maxAwaitingAck", "max awaiting ack", selected.maxAwaitingAck],
                  ] as const
                ).map(([field, label, current]) => (
                  <label key={field} className="flex flex-col gap-1 text-xs text-muted-foreground">
                    {label} <span className="text-faint">(now {current ?? "none"})</span>
                    <input
                      type="number"
                      min={0}
                      aria-label={label}
                      className="control w-28"
                      value={draft[field]}
                      onChange={(event) => setDraft({ ...draft, [field]: event.target.value })}
                    />
                  </label>
                ))}
                {(
                  [
                    ["windowStart", "window start"],
                    ["windowEnd", "window end"],
                  ] as const
                ).map(([field, label]) => (
                  <label key={field} className="flex flex-col gap-1 text-xs text-muted-foreground">
                    {label}
                    <input
                      type="time"
                      aria-label={label}
                      className="control"
                      value={draft[field]}
                      onChange={(event) => setDraft({ ...draft, [field]: event.target.value })}
                    />
                  </label>
                ))}
                <label className="flex flex-col gap-1 text-xs text-muted-foreground">
                  time zone
                  <input
                    type="text"
                    aria-label="time zone"
                    placeholder={selected.timeZoneId}
                    className="control w-40"
                    value={draft.timeZoneId}
                    onChange={(event) => setDraft({ ...draft, timeZoneId: event.target.value })}
                  />
                </label>
                <label className="flex flex-col gap-1 text-xs text-muted-foreground">
                  priority <span className="text-faint">(now {selected.priority})</span>
                  <select
                    aria-label="priority"
                    className="control w-28"
                    value={draft.priority}
                    onChange={(event) => setDraft({ ...draft, priority: event.target.value })}
                  >
                    <option value="">keep</option>
                    <option value="High">High</option>
                    <option value="Normal">Normal</option>
                    <option value="Low">Low</option>
                  </select>
                </label>
                <label className="flex flex-col gap-1 text-xs text-muted-foreground">
                  end date <span className="text-faint">(now {selected.endDate ?? "open"})</span>
                  <input
                    type="date"
                    aria-label="end date"
                    className="control"
                    value={draft.endDate}
                    onChange={(event) => setDraft({ ...draft, endDate: event.target.value })}
                  />
                </label>
                <div className="flex flex-col gap-1 text-xs text-muted-foreground">
                  excluded days <span className="text-faint">(now {selected.excludedDays.length === 0 ? "none" : selected.excludedDays.join(", ")})</span>
                  <div className="flex flex-wrap items-center gap-3">
                    {(["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"] as const).map((day) => (
                      <Checkbox
                        key={day}
                        checked={draft.excludedDays.includes(day)}
                        onChange={(on) =>
                          setDraft({
                            ...draft,
                            excludedDays: on
                              ? [...draft.excludedDays, day]
                              : draft.excludedDays.filter((d) => d !== day),
                          })
                        }
                        label={day.slice(0, 3)}
                      />
                    ))}
                  </div>
                </div>
                <Checkbox
                  checked={draft.clearDailyQuota}
                  onChange={(clearDailyQuota) => setDraft({ ...draft, clearDailyQuota })}
                  label="clear daily quota"
                />
                <Checkbox
                  checked={draft.clearWindow}
                  onChange={(clearWindow) => setDraft({ ...draft, clearWindow })}
                  label="clear window"
                />
                <Checkbox
                  checked={draft.clearExcludedDays}
                  onChange={(clearExcludedDays) => setDraft({ ...draft, clearExcludedDays })}
                  label="clear excluded days"
                />
                <Checkbox
                  checked={draft.clearEndDate}
                  onChange={(clearEndDate) => setDraft({ ...draft, clearEndDate })}
                  label="clear end date"
                />
                {selected.maxAwaitingAck != null && (
                  <Checkbox
                    checked={draft.clearMaxAwaitingAck}
                    onChange={(clearMaxAwaitingAck) => setDraft({ ...draft, clearMaxAwaitingAck })}
                    label="clear max awaiting ack"
                  />
                )}
                {selected.suspendWindow !== undefined && (
                  <>
                    <label className="flex flex-col gap-1 text-xs text-muted-foreground">
                      suspend at failure ratio <span className="text-faint">(now {selected.suspendOnFailureRatio ?? "off"})</span>
                      <input
                        type="number"
                        min={0}
                        max={1}
                        step="any"
                        aria-label="suspend at failure ratio"
                        className="control w-28"
                        value={draft.suspendOnFailureRatio}
                        onChange={(event) => setDraft({ ...draft, suspendOnFailureRatio: event.target.value })}
                      />
                    </label>
                    {(
                      [
                        ["suspendWindow", "suspend window", selected.suspendWindow],
                        ["suspendMinSample", "minimum sample", selected.suspendMinSample],
                      ] as const
                    ).map(([field, label, current]) => (
                      <label key={field} className="flex flex-col gap-1 text-xs text-muted-foreground">
                        {label} <span className="text-faint">(now {current ?? "—"} outcomes)</span>
                        <input
                          type="number"
                          min={1}
                          aria-label={label}
                          className="control w-28"
                          value={draft[field]}
                          onChange={(event) => setDraft({ ...draft, [field]: event.target.value })}
                        />
                      </label>
                    ))}
                    {selected.suspendOnFailureRatio != null && (
                      <Checkbox
                        checked={draft.clearSuspendOnFailureRatio}
                        onChange={(clearSuspendOnFailureRatio) => setDraft({ ...draft, clearSuspendOnFailureRatio })}
                        label="turn auto-suspend off"
                      />
                    )}
                  </>
                )}
                {BEFORE_START.has(selected.state) && (
                  <>
                    <label className="flex flex-col gap-1 text-xs text-muted-foreground">
                      start, in {draft.timeZoneId.trim() || selected.timeZoneId}{" "}
                      <span className="text-faint">
                        (now {selected.startAt ? formatInZone(selected.startAt, selected.timeZoneId) : "as soon as it is ready"})
                      </span>
                      <input
                        type="datetime-local"
                        aria-label="start"
                        className="control"
                        value={draft.startLocal}
                        onChange={(event) => setDraft({ ...draft, startLocal: event.target.value, startChoice: "" })}
                      />
                    </label>
                    {selected.startAt && (
                      <Checkbox
                        checked={draft.clearStartAt}
                        onChange={(clearStartAt) => setDraft({ ...draft, clearStartAt })}
                        label="clear start"
                      />
                    )}
                  </>
                )}
                {ambiguous?.kind === "ambiguous" && (
                  <fieldset className="flex flex-col gap-1 text-xs text-muted-foreground">
                    <legend>which {draft.startLocal.split("T")[1]}?</legend>
                    {(["earlier", "later"] as const).map((choice) => (
                      <label key={choice} className="flex items-center gap-1">
                        <input
                          type="radio"
                          name="start-choice"
                          checked={draft.startChoice === choice}
                          onChange={() => setDraft({ ...draft, startChoice: choice })}
                        />
                        {choice === "earlier" ? "the first" : "the second"} ({ambiguous[choice].offset})
                      </label>
                    ))}
                  </fieldset>
                )}
                {problem && (
                  <p role="alert" className="w-full text-xs text-danger">
                    {problem}
                  </p>
                )}
                {patched && (
                  <VerbButton
                    label="throttle"
                    confirm={`Change the release policy of ${selected.name} to ${describeThrottle(patch, zone)}?`}
                    execute={() => asOutcome(client.throttleCampaign(selected.id, patch))}
                    onDone={(result) => {
                      if (result.kind === "ok") setDraft(EMPTY_DRAFT);
                      settle(result);
                    }}
                    quiet
                  />
                )}
              </div>
            </div>
          )}

          <h3 className="control-label mb-1 mt-4 block">
            Failed items{failures.length === 0 ? " — none" : ` (${failures.length} shown)`}
          </h3>
          {failures.length > 0 && (
            <>
              <ul className="space-y-1">
                {failures.map((item) => (
                  <li key={item.seq} className="flex items-baseline gap-2 text-xs">
                    <span className="font-mono">#{item.seq}</span>
                    <span className="text-danger">{item.error ?? "no error recorded"}</span>
                    {item.completedAt && <span className="text-faint">{item.completedAt}</span>}
                  </li>
                ))}
              </ul>
              <p className="mt-1 text-xs text-faint">
                Repair has one home: replay these items from the run console, not from here.
              </p>
            </>
          )}

          <h3 className="control-label mb-1 mt-4 block">Verb log</h3>
          {/*
            NOT the AuditBlock: that composite renders property-level old→new rows of the
            audit-trail module. A campaign's audit is verb-level (who ran what, why), so
            forcing it into that shape would invent fields the server never sent.
          */}
          <ul className="space-y-1">
            {audit.map((entry) => (
              <li key={entry.id} className="flex flex-wrap items-baseline gap-2 text-xs">
                <span className="text-faint">{entry.at}</span>
                <span className="font-medium">{entry.action}</span>
                <span>{entry.actor}</span>
                {entry.detail && <span className="text-muted-foreground">{entry.detail}</span>}
              </li>
            ))}
            {audit.length === 0 && <li className="text-xs text-faint">No verbs recorded yet.</li>}
          </ul>
        </section>
      )}
      </Sheet>
    </div>
  );
}
