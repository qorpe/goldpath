import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { AdminClient, type CampaignInfo } from "./adminClient";
import { CampaignPanel, ceilingProvenance, describeThrottle, failureRatioNow, formatInZone, inFlightRows, resolveStart, startProblem, suspendPolicy, suspendProblem, toCeiling, toThrottle, zoneReadable } from "./CampaignPanel";

const emptyDraft = {
  tps: "", dailyQuota: "", maxInFlight: "", windowStart: "", windowEnd: "", timeZoneId: "",
  clearDailyQuota: false, clearWindow: false,
  excludedDays: [] as string[], endDate: "", maxAttempts: "", clearExcludedDays: false, clearEndDate: false, priority: "",
  startLocal: "", startChoice: "" as "" | "earlier" | "later", clearStartAt: false,
  maxAwaitingAck: "", clearMaxAwaitingAck: false,
  suspendOnFailureRatio: "", clearSuspendOnFailureRatio: false, suspendWindow: "", suspendMinSample: "",
};

const campaign = (over: Partial<CampaignInfo> = {}): CampaignInfo => ({
  id: "c1a2b3c4-0000-4000-8000-000000000001",
  type: "welcome-sms",
  name: "june-welcome",
  state: "Running",
  enumeratedThrough: 10_000,
  enumerationComplete: true,
  releasedThrough: 2_500,
  succeededCount: 2_400,
  failedCount: 40,
  inFlight: 60,
  remaining: 7_500,
  tps: 25,
  dailyQuota: 5_000,
  releasedToday: 2_500,
  maxInFlight: 100,
  windowStart: "09:00:00",
  windowEnd: "20:00:00",
  timeZoneId: "Europe/Istanbul",
  excludedDays: [],
  endDate: null,
  maxAttempts: 1,
  priority: "Normal",
  windowOpenNow: true,
  etaSecondsAtCurrentTps: 300,
  createdAt: "2026-07-27T06:00:00Z",
  createdBy: "ops@example.com",
  lastVerb: "resume",
  ...over,
});

interface Routes {
  list?: unknown;
  detail?: unknown;
  failures?: unknown;
  audit?: unknown;
  verb?: { status: number; body: unknown };
  /** The ceilings route's answer; a number is a status to fail with. */
  ceilings?: unknown;
}

function client(routes: Routes = {}) {
  const posted: { url: string; body: BodyInit | null | undefined }[] = [];
  const fetcher = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const json = (body: unknown, status = 200) =>
      new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });

    if (init?.method === "POST") {
      posted.push({ url, body: init.body });
      const verb = routes.verb ?? { status: 200, body: { ok: true, message: "paused" } };
      return json(verb.body, verb.status);
    }

    if (url.includes("/campaign/ceilings")) {
      return typeof routes.ceilings === "number" ? json({}, routes.ceilings) : json(routes.ceilings ?? []);
    }
    if (url.includes("/failures")) return json(routes.failures ?? []);
    if (url.includes("/audit")) return json(routes.audit ?? []);
    if (url.includes("/campaign/?")) return json(routes.list ?? [campaign()]);
    if (url.includes("/campaign/")) return json(routes.detail ?? campaign());
    return new Response("not found", { status: 404 });
  }) as typeof fetch;

  return { client: new AdminClient({ fetcher }), posted };
}

const open = async (name = "june-welcome") => userEvent.click(await screen.findByRole("button", { name }));

describe("the throttle patch (a null field KEEPS the server's current value)", () => {
  const draft = { ...emptyDraft };

  it("R1: the new dials travel only when touched — and clears are explicit", () => {
    expect(toThrottle({ ...draft, excludedDays: ["Saturday", "Sunday"], endDate: "2026-08-10", maxAttempts: "3" }))
      .toEqual({ excludedDays: ["Saturday", "Sunday"], endDate: "2026-08-10", maxAttempts: 3 });
    expect(toThrottle({ ...draft, clearExcludedDays: true, clearEndDate: true }))
      .toEqual({ clearExcludedDays: true, clearEndDate: true });
  });

  it("sends nothing for an untouched form", () => {
    expect(toThrottle(draft)).toEqual({});
  });

  it("R2.5: priority travels only when chosen, and the confirm line names it", () => {
    expect(toThrottle({ ...draft, priority: "High" })).toEqual({ priority: "High" });
    expect(describeThrottle({ priority: "Low", tps: 5 })).toBe("5 tps, priority Low");
  });

  it("sends only what the operator typed", () => {
    expect(toThrottle({ ...draft, tps: "40", timeZoneId: " Europe/Istanbul " })).toEqual({
      tps: 40,
      timeZoneId: "Europe/Istanbul",
    });
  });

  it("keeps 0 — a zero rate is a real instruction, not an empty box", () => {
    expect(toThrottle({ ...draft, tps: "0" })).toEqual({ tps: 0 });
  });

  it("clearing is explicit: a blank box cannot say 'no quota'", () => {
    expect(toThrottle({ ...draft, clearDailyQuota: true, clearWindow: true })).toEqual({
      clearDailyQuota: true,
      clearWindow: true,
    });
  });

  it("describes the change in the operator's words", () => {
    expect(describeThrottle({ tps: 40, clearWindow: true })).toBe("40 tps, no window (release around the clock)");
  });
});

describe("R3.4: the acknowledgement ceiling in the governor", () => {
  const draft = { ...emptyDraft };

  it("the ceiling travels only when typed, and a clear wins over a typed value", () => {
    expect(toThrottle({ ...draft, maxAwaitingAck: "2000" })).toEqual({ maxAwaitingAck: 2000 });
    expect(toThrottle({ ...draft, clearMaxAwaitingAck: true })).toEqual({ clearMaxAwaitingAck: true });
    // The server applies the clear when both arrive, so the console sends (and confirms) only the clear.
    expect(toThrottle({ ...draft, maxAwaitingAck: "2000", clearMaxAwaitingAck: true })).toEqual({ clearMaxAwaitingAck: true });
    expect(describeThrottle({ maxAwaitingAck: 2000 })).toBe("max awaiting acknowledgement 2000");
    expect(describeThrottle({ clearMaxAwaitingAck: true })).toBe("no acknowledgement ceiling (an acceptance holds an in-flight slot)");
  });

  it("without the field, one in-flight ceiling — and the acceptances are said to hold its slots", () => {
    expect(inFlightRows(campaign({ inFlight: 60, maxInFlight: 100, maxAwaitingAck: null, awaitingAck: 45 }))).toEqual([
      { key: "In flight", value: "60 of 100 allowed" },
      { key: "Awaiting acknowledgement", value: "45 — each holds an in-flight slot (no acknowledgement ceiling)" },
    ]);
    // An app on an older train sends neither field: the row it cannot fill is not invented.
    expect(inFlightRows(campaign({ inFlight: 60, maxInFlight: 100 }))).toEqual([{ key: "In flight", value: "60 of 100 allowed" }]);
  });

  it("with the field, live calls under MaxInFlight and everything in flight under MaxAwaitingAck", () => {
    expect(inFlightRows(campaign({ inFlight: 46, maxInFlight: 10, maxAwaitingAck: 50, awaitingAck: 40 }))).toEqual([
      { key: "Live calls", value: "6 of 10 allowed" },
      { key: "Awaiting acknowledgement", value: "40 · 46 in flight of 50 allowed" },
    ]);
    // A field set with no count yet (never on a preview.10 app, which always sends it) reads zero acceptances.
    expect(inFlightRows(campaign({ inFlight: 3, maxInFlight: 10, maxAwaitingAck: 50 }))[0]).toEqual({ key: "Live calls", value: "3 of 10 allowed" });
  });

  it("the governor shows both ceilings and the count, and edits the ceiling through throttle", async () => {
    const detail = campaign({ inFlight: 46, maxInFlight: 10, maxAwaitingAck: 50, awaitingAck: 40 });
    const { client: api, posted } = client({ list: [detail], detail, verb: { status: 200, body: { ok: true, message: "policy updated" } } });
    render(<CampaignPanel client={api} />);

    await open();
    expect(await screen.findByText("6 of 10 allowed")).toBeInTheDocument();
    expect(screen.getByText("40 · 46 in flight of 50 allowed")).toBeInTheDocument();
    const box = screen.getByLabelText("max awaiting ack");
    expect(box.closest("label")).toHaveTextContent("(now 50)");

    await userEvent.type(box, "2000");
    await userEvent.click(screen.getByRole("button", { name: "throttle" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm throttle" });
    expect(dialog).toHaveTextContent("max awaiting acknowledgement 2000");
    await userEvent.click(within(dialog).getByRole("button", { name: "throttle" }));
    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0].url).toContain(`/goldpath/admin/campaign/${detail.id}/throttle`);
    expect(JSON.parse(String(posted[0].body))).toEqual({ maxAwaitingAck: 2000 });
  });

  it("the clear box is offered only while a ceiling is set, and posts the clear alone", async () => {
    const detail = campaign({ maxAwaitingAck: 50, awaitingAck: 0 });
    const { client: api, posted } = client({ list: [detail], detail, verb: { status: 200, body: { ok: true, message: "policy updated" } } });
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.click(await screen.findByLabelText("clear max awaiting ack"));
    await userEvent.click(screen.getByRole("button", { name: "throttle" }));
    await userEvent.click(within(screen.getByRole("alertdialog", { name: "confirm throttle" })).getByRole("button", { name: "throttle" }));
    await waitFor(() => expect(posted).toHaveLength(1));
    expect(JSON.parse(String(posted[0].body))).toEqual({ clearMaxAwaitingAck: true });
  });

  it("no clear box on a campaign without the ceiling — there is nothing to clear", async () => {
    const { client: api } = client();
    render(<CampaignPanel client={api} />);
    await open();
    expect(await screen.findByLabelText("max awaiting ack")).toBeInTheDocument();
    expect(screen.queryByLabelText("clear max awaiting ack")).not.toBeInTheDocument();
  });
});

describe("R3.2: the target-system ceiling that binds a campaign", () => {
  const deviceCore = {
    kind: "TargetSystem",
    name: "device-core",
    maxTps: 200,
    codeMaxTps: 200,
    types: ["config-push", "firmware-push"],
    updatedAt: "2026-11-14T01:00:00+00:00",
    updatedBy: "system",
  };
  const ceilings = [
    { kind: "Global", name: "*", maxTps: null, codeMaxTps: null, types: ["config-push", "firmware-push"], updatedAt: "2026-11-14T01:00:00+00:00", updatedBy: "system" },
    deviceCore,
  ];

  it("a whole number of at least one is a ceiling; anything else is not", () => {
    expect(toCeiling("100")).toBe(100);
    expect(toCeiling(" 7 ")).toBe(7);
    for (const raw of ["", "0", "-5", "1.5", "1e3", "abc", "2147483648"]) expect(toCeiling(raw)).toBeNull();
  });

  it("names who moved the row, the leader's seed, or a row not written yet", () => {
    expect(ceilingProvenance(deviceCore)).toBe("seeded from code at 2026-11-14T01:00:00+00:00");
    expect(ceilingProvenance({ ...deviceCore, updatedBy: "ops@example.com" })).toBe("2026-11-14T01:00:00+00:00 by ops@example.com");
    expect(ceilingProvenance({ ...deviceCore, updatedAt: "0001-01-01T00:00:00+00:00" })).toBe("the code value — the leader has not written its row yet");
  });

  it("the governor shows the system's ceiling and the types sharing it, and edits it through the ceiling verb", async () => {
    const detail = campaign({ type: "config-push", targetSystem: "device-core" });
    const { client: api, posted } = client({ list: [detail], detail, ceilings, verb: { status: 200, body: { ok: true, message: "ceiling: target system 'device-core' is now 100/s." } } });
    render(<CampaignPanel client={api} />);

    await open();
    expect(await screen.findByText("200/s, shared by config-push, firmware-push (code seeds 200/s)")).toBeInTheDocument();
    expect(screen.getByText("seeded from code at 2026-11-14T01:00:00+00:00")).toBeInTheDocument();

    await userEvent.type(screen.getByLabelText("target-system ceiling"), "100");
    await userEvent.click(screen.getByRole("button", { name: "set ceiling" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm set ceiling" });
    expect(dialog).toHaveTextContent("Change device-core's ceiling from 200/s to 100/s? It binds every campaign of config-push, firmware-push.");
    await userEvent.click(within(dialog).getByRole("button", { name: "set ceiling" }));
    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0].url).toContain("/goldpath/admin/campaign/ceilings/target-systems/device-core/throttle");
    expect(JSON.parse(String(posted[0].body))).toEqual({ maxTps: 100 });
    expect(await screen.findByText("ceiling: target system 'device-core' is now 100/s.")).toBeInTheDocument();
  });

  it("a value the verb would refuse is named before anything is sent", async () => {
    const detail = campaign({ targetSystem: "device-core" });
    const { client: api, posted } = client({ list: [detail], detail, ceilings });
    render(<CampaignPanel client={api} />);

    await open();
    const box = await screen.findByLabelText("target-system ceiling");
    await userEvent.type(box, "0");
    expect(screen.getByRole("alert")).toHaveTextContent("A ceiling is a whole number of at least 1");
    expect(screen.queryByRole("button", { name: "set ceiling" })).not.toBeInTheDocument();
    expect(posted).toHaveLength(0);
  });

  it("a campaign whose type names no system has no ceiling section", async () => {
    const { client: api } = client({ ceilings });
    render(<CampaignPanel client={api} />);
    await open();
    await screen.findByText("Policy & provenance");
    expect(screen.queryByText("Target-system ceiling")).not.toBeInTheDocument();
  });

  it("a server that cannot answer the ceilings says so instead of showing a number", async () => {
    const detail = campaign({ targetSystem: "device-core" });
    const { client: api } = client({ list: [detail], detail, ceilings: 404 });
    render(<CampaignPanel client={api} />);
    await open();
    expect(await screen.findByText("not available from this server")).toBeInTheDocument();
    expect(screen.queryByLabelText("target-system ceiling")).not.toBeInTheDocument();
  });
});

describe("R3.1: a scheduled start, read in the policy time zone", () => {
  const draft = { ...emptyDraft };

  it("one local time is usually one instant", () => {
    expect(resolveStart("2026-11-02T09:00", "Europe/Istanbul")).toEqual({
      kind: "ok",
      instant: { utc: "2026-11-02T06:00:00.000Z", offset: "UTC+03:00" },
    });
  });

  it("the spring-forward gap does not exist, so it is refused", () => {
    // Berlin skips 02:00–03:00 on 2026-03-29.
    expect(resolveStart("2026-03-29T02:30", "Europe/Berlin")).toEqual({ kind: "gap" });
    expect(startProblem({ ...draft, startLocal: "2026-03-29T02:30" }, "Europe/Berlin"))
      .toBe("02:30 on 2026-03-29 does not exist in Europe/Berlin: the clocks skip that hour. Choose another time.");
    expect(toThrottle({ ...draft, startLocal: "2026-03-29T02:30" }, "Europe/Berlin")).toEqual({});
  });

  it("the repeated hour is two instants, and the operator says which", () => {
    // Berlin repeats 02:00–03:00 on 2026-10-25: first at +02:00, then at +01:00.
    expect(resolveStart("2026-10-25T02:30", "Europe/Berlin")).toEqual({
      kind: "ambiguous",
      earlier: { utc: "2026-10-25T00:30:00.000Z", offset: "UTC+02:00" },
      later: { utc: "2026-10-25T01:30:00.000Z", offset: "UTC+01:00" },
    });
    const ambiguous = { ...draft, startLocal: "2026-10-25T02:30" };
    expect(startProblem(ambiguous, "Europe/Berlin")).toBe("02:30 on 2026-10-25 happens twice in Europe/Berlin: say which one.");
    expect(toThrottle(ambiguous, "Europe/Berlin")).toEqual({});
    expect(toThrottle({ ...ambiguous, startChoice: "later" }, "Europe/Berlin")).toEqual({ startAt: "2026-10-25T01:30:00.000Z" });
    expect(startProblem({ ...ambiguous, startChoice: "earlier" }, "Europe/Berlin")).toBeNull();
  });

  it("a zone changed in the same patch is the one the start is read in", () => {
    expect(toThrottle({ ...draft, startLocal: "2026-11-02T09:00", timeZoneId: "Europe/Berlin" }, "Europe/Istanbul"))
      .toEqual({ timeZoneId: "Europe/Berlin", startAt: "2026-11-02T08:00:00.000Z" });
    // ...and the confirm line shows the start in that zone, not the one the policy had.
    expect(describeThrottle({ timeZoneId: "Europe/Berlin", startAt: "2026-11-02T08:00:00.000Z" }, "Europe/Istanbul"))
      .toBe("time zone Europe/Berlin, start 2026-11-02 09:00 Europe/Berlin (2026-11-02T08:00:00.000Z)");
  });

  it("a date the calendar does not have is refused, not rolled over", () => {
    for (const local of ["2026-02-30T09:00", "2027-02-29T09:00", "2026-04-31T09:00", "2026-11-02T24:00", "2026-13-01T09:00", "2026-11-02T09:60"]) {
      expect(resolveStart(local, "Europe/Istanbul")).toEqual({ kind: "invalid" });
    }
    expect(resolveStart("2028-02-29T09:00", "Europe/Istanbul")).toEqual({ kind: "ok", instant: { utc: "2028-02-29T06:00:00.000Z", offset: "UTC+03:00" } });
    // A two-digit year stays itself (Date.UTC would read 0050 as 1950).
    expect(resolveStart("0050-06-01T12:00", "UTC")).toEqual({ kind: "ok", instant: { utc: "0050-06-01T12:00:00.000Z", offset: "UTC+00:00" } });
  });

  it("a Windows zone id the server accepts is named as the problem, not the time", () => {
    expect(zoneReadable("Europe/Istanbul")).toBe(true);
    expect(zoneReadable("Turkey Standard Time")).toBe(false);
    expect(startProblem({ ...draft, startLocal: "2026-11-02T09:00" }, "Turkey Standard Time"))
      .toBe("The console reads IANA time zone ids; 'Turkey Standard Time' is not one. Set an IANA zone (e.g. Europe/Istanbul) in this same patch.");
    // Setting an IANA zone in the same patch makes the start readable.
    expect(startProblem({ ...draft, startLocal: "2026-11-02T09:00", timeZoneId: "Europe/Istanbul" }, "Turkey Standard Time")).toBeNull();
  });

  it("an unreadable time or an unknown zone is refused, never guessed", () => {
    expect(resolveStart("tomorrow", "Europe/Berlin")).toEqual({ kind: "invalid" });
    expect(resolveStart("2026-11-02T09:00", "Mars/Olympus")).toEqual({ kind: "invalid" });
    expect(startProblem({ ...draft, startLocal: "2026-02-30T09:00" }, "Europe/Berlin")).toBe("2026-02-30T09:00 cannot be read in Europe/Berlin.");
    expect(formatInZone("2026-11-02T06:00:00Z", "Mars/Olympus")).toBe("2026-11-02T06:00:00Z");
  });

  it("clearing the start wins over a typed one, and the confirm line names both", () => {
    expect(toThrottle({ ...draft, startLocal: "2026-11-02T09:00", clearStartAt: true }, "Europe/Istanbul")).toEqual({ clearStartAt: true });
    expect(startProblem({ ...draft, startLocal: "2026-03-29T02:30", clearStartAt: true }, "Europe/Berlin")).toBeNull();
    expect(describeThrottle({ clearStartAt: true })).toBe("no scheduled start (it starts as soon as it is ready)");
    expect(describeThrottle({ startAt: "2026-11-02T06:00:00.000Z" }, "Europe/Istanbul"))
      .toBe("start 2026-11-02 09:00 Europe/Istanbul (2026-11-02T06:00:00.000Z)");
  });
});

describe("the campaign governor panel", () => {
  it("lists campaigns with the pacer's numbers", async () => {
    const { client: api } = client();
    render(<CampaignPanel client={api} />);

    expect(await screen.findByRole("button", { name: "june-welcome" })).toBeInTheDocument();
    const row = screen.getByRole("row", { name: /june-welcome/ });
    expect(row).toHaveTextContent("2500");   // released
    expect(row).toHaveTextContent("7500");   // remaining
  });

  it("filters by state through the contract's own parameter", async () => {
    const seen: string[] = [];
    const fetcher = (async (input: RequestInfo | URL) => {
      seen.push(String(input));
      return new Response(JSON.stringify([]), { status: 200, headers: { "content-type": "application/json" } });
    }) as typeof fetch;
    render(<CampaignPanel client={new AdminClient({ fetcher })} />);

    await userEvent.click(await screen.findByRole("button", { name: /State/ }));
    await userEvent.click(await screen.findByRole("menuitemcheckbox", { name: /Paused/ }));
    await userEvent.click(await screen.findByRole("menuitemcheckbox", { name: /Running/ }));
    await userEvent.keyboard("{Escape}");
    // R3: both selections travel as REPEATED params — OR on the server.
    await waitFor(() => expect(seen.some((url) => url.includes("state=Paused") && url.includes("state=Running"))).toBe(true));
  });

  it("R3.1: Ready is a state to filter by", async () => {
    const seen: string[] = [];
    const fetcher = (async (input: RequestInfo | URL) => {
      seen.push(String(input));
      return new Response(JSON.stringify([]), { status: 200, headers: { "content-type": "application/json" } });
    }) as typeof fetch;
    render(<CampaignPanel client={new AdminClient({ fetcher })} />);

    await userEvent.click(await screen.findByRole("button", { name: /State/ }));
    await userEvent.click(await screen.findByRole("menuitemcheckbox", { name: /Ready/ }));
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(seen.some((url) => url.includes("state=Ready"))).toBe(true));
  });

  it("R3.1: a Ready campaign shows its start in the policy time zone, is live, and can have the start moved", async () => {
    const ready = campaign({ state: "Ready", releasedThrough: 0, startAt: "2026-11-02T06:00:00Z" });
    const { client: api, posted } = client({ list: [ready], detail: ready, verb: { status: 200, body: { ok: true, message: "policy updated" } } });
    render(<CampaignPanel client={api} />);

    await open();
    const detail = await screen.findByTestId("campaign-detail");
    expect(detail).toHaveTextContent("Start2026-11-02 09:00 Europe/Istanbul (2026-11-02T06:00:00Z)");
    expect(screen.getByRole("button", { name: "pause" })).toBeInTheDocument();   // Ready is live

    await userEvent.type(screen.getByLabelText("start"), "2026-11-03T10:30");
    await userEvent.click(screen.getByRole("button", { name: "throttle" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm throttle" });
    expect(dialog).toHaveTextContent("start 2026-11-03 10:30 Europe/Istanbul (2026-11-03T07:30:00.000Z)");
    await userEvent.click(within(dialog).getByRole("button", { name: "throttle" }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(JSON.parse(String(posted[0].body))).toEqual({ startAt: "2026-11-03T07:30:00.000Z" });
  });

  it("R3.1: clearing the start posts the explicit clear", async () => {
    const ready = campaign({ state: "Ready", releasedThrough: 0, startAt: "2026-11-02T06:00:00Z" });
    const { client: api, posted } = client({ list: [ready], detail: ready });
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.click(await screen.findByRole("checkbox", { name: "clear start" }));
    await userEvent.click(screen.getByRole("button", { name: "throttle" }));
    await userEvent.click(within(screen.getByRole("alertdialog", { name: "confirm throttle" })).getByRole("button", { name: "throttle" }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(JSON.parse(String(posted[0].body))).toEqual({ clearStartAt: true });
  });

  it("R3.1: a start in the spring-forward gap is refused before anything is sent", async () => {
    const ready = campaign({ state: "Ready", releasedThrough: 0, timeZoneId: "Europe/Berlin", startAt: null });
    const { client: api, posted } = client({ list: [ready], detail: ready });
    render(<CampaignPanel client={api} />);

    await open();
    expect(await screen.findByTestId("campaign-detail")).toHaveTextContent("Startas soon as it is ready");
    expect(screen.queryByRole("checkbox", { name: "clear start" })).toBeNull();   // nothing to clear
    await userEvent.type(screen.getByLabelText("start"), "2026-03-29T02:30");
    expect(screen.getByRole("alert")).toHaveTextContent("02:30 on 2026-03-29 does not exist in Europe/Berlin");
    expect(screen.queryByRole("button", { name: "throttle" })).toBeNull();
    expect(posted).toHaveLength(0);
  });

  it("R3.1: a start in the repeated hour asks which one, and sends the one chosen", async () => {
    const ready = campaign({ state: "Ready", releasedThrough: 0, timeZoneId: "Europe/Berlin", startAt: null });
    const { client: api, posted } = client({ list: [ready], detail: ready });
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.type(await screen.findByLabelText("start"), "2026-10-25T02:30");
    expect(screen.getByRole("alert")).toHaveTextContent("02:30 on 2026-10-25 happens twice in Europe/Berlin: say which one.");
    expect(screen.queryByRole("button", { name: "throttle" })).toBeNull();

    await userEvent.click(screen.getByRole("radio", { name: "the second (UTC+01:00)" }));
    expect(screen.queryByRole("alert")).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "throttle" }));
    await userEvent.click(within(screen.getByRole("alertdialog", { name: "confirm throttle" })).getByRole("button", { name: "throttle" }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(JSON.parse(String(posted[0].body))).toEqual({ startAt: "2026-10-25T01:30:00.000Z" });
  });

  it("R3.1: a policy in a zone the browser cannot read shows the start as the instant alone", async () => {
    const ready = campaign({ state: "Ready", releasedThrough: 0, timeZoneId: "Turkey Standard Time", startAt: "2026-11-02T06:00:00Z" });
    const { client: api, posted } = client({ list: [ready], detail: ready });
    render(<CampaignPanel client={api} />);

    await open();
    const detail = await screen.findByTestId("campaign-detail");
    expect(detail).toHaveTextContent("Start2026-11-02T06:00:00Z");
    expect(detail).not.toHaveTextContent("Turkey Standard Time (2026");   // never a UTC instant beside the zone
    await userEvent.type(screen.getByLabelText("start"), "2026-11-03T10:30");
    expect(screen.getByRole("alert")).toHaveTextContent("The console reads IANA time zone ids; 'Turkey Standard Time' is not one.");
    expect(screen.queryByRole("button", { name: "throttle" })).toBeNull();
    expect(posted).toHaveLength(0);
  });

  it("R3.1: a start left in the draft is not sent once a refresh shows the campaign running", async () => {
    const ready = campaign({ state: "Ready", releasedThrough: 0, timeZoneId: "Europe/Berlin", startAt: null });
    const routes: Routes = { list: [ready], detail: ready };
    const { client: api, posted } = client(routes);
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.type(await screen.findByLabelText("start"), "2026-10-25T02:30");
    await userEvent.click(screen.getByRole("radio", { name: "the second (UTC+01:00)" }));
    await userEvent.type(screen.getByLabelText("tps"), "40");

    routes.detail = campaign({ timeZoneId: "Europe/Berlin", startAt: null });   // the pacer started it meanwhile
    const refreshes = screen.getAllByRole("button", { name: "Refresh" });
    await userEvent.click(refreshes[refreshes.length - 1]);
    await waitFor(() => expect(screen.queryByLabelText("start")).toBeNull());
    expect(screen.queryByRole("radio", { name: "the second (UTC+01:00)" })).toBeNull();

    await userEvent.click(screen.getByRole("button", { name: "throttle" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm throttle" });
    expect(dialog).not.toHaveTextContent("start");
    await userEvent.click(within(dialog).getByRole("button", { name: "throttle" }));
    await waitFor(() => expect(posted).toHaveLength(1));
    expect(JSON.parse(String(posted[0].body))).toEqual({ tps: 40 });
  });

  it("R3.1: once running, the start is shown but can no longer be moved", async () => {
    const running = campaign({ startAt: "2026-07-27T06:00:00Z" });
    const { client: api } = client({ list: [running], detail: running });
    render(<CampaignPanel client={api} />);

    await open();
    expect(await screen.findByTestId("campaign-detail")).toHaveTextContent("Start2026-07-27 09:00 Europe/Istanbul");
    expect(screen.queryByLabelText("start")).toBeNull();
  });

  it("shows the policy in force, including what the quota and window mean right now", async () => {
    const { client: api } = client();
    render(<CampaignPanel client={api} />);

    await open();
    const detail = await screen.findByTestId("campaign-detail");
    expect(detail).toHaveTextContent("2500 of 5000 today");
    expect(detail).toHaveTextContent("09:00:00–20:00:00 Europe/Istanbul");
    expect(detail).toHaveTextContent("open now");
    // The ETA is arithmetic at the CURRENT rate — labelled as such, never as a promise.
    expect(detail).toHaveTextContent("~5m at 25 tps");
  });

  it("says when the window is closed — that is policy, not a failure", async () => {
    const { client: api } = client({ detail: campaign({ windowOpenNow: false }), list: [campaign({ windowOpenNow: false })] });
    render(<CampaignPanel client={api} />);

    await open();
    expect(await screen.findByText("outside the release window")).toBeInTheDocument();
  });

  it("a running campaign offers pause and abort — never resume", async () => {
    const { client: api } = client();
    render(<CampaignPanel client={api} />);

    await open();
    await screen.findByTestId("campaign-detail");
    expect(screen.getByRole("button", { name: "pause" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "abort" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "resume" })).toBeNull();
  });

  it("a paused campaign offers resume, and a finished one offers nothing", async () => {
    const paused = client({ detail: campaign({ state: "Paused" }), list: [campaign({ state: "Paused" })] });
    const { unmount } = render(<CampaignPanel client={paused.client} />);
    await open();
    expect(await screen.findByRole("button", { name: "resume" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "pause" })).toBeNull();
    unmount();

    const done = client({ detail: campaign({ state: "Completed" }), list: [campaign({ state: "Completed" })] });
    render(<CampaignPanel client={done.client} />);
    await open();
    await screen.findByTestId("campaign-detail");
    expect(screen.queryByRole("button", { name: "abort" })).toBeNull();
    expect(screen.queryByRole("button", { name: "throttle" })).toBeNull();
  });

  it("aborting names the cost, demands a reason, and posts the frozen route", async () => {
    const { client: api, posted } = client();
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.click(await screen.findByRole("button", { name: "abort" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm abort" });
    expect(dialog).toHaveTextContent("7500 remaining items are stamped Aborted");
    expect(within(dialog).getByRole("button", { name: "abort" })).toBeDisabled();

    await userEvent.type(within(dialog).getByLabelText("reason (required)"), "wrong audience");
    await userEvent.click(within(dialog).getByRole("button", { name: "abort" }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0].url).toContain(`/goldpath/admin/campaign/${campaign().id}/abort`);
    expect(JSON.parse(String(posted[0].body))).toEqual({ reason: "wrong audience" });
  });

  it("throttling posts ONLY the changed fields, after naming them in the confirm", async () => {
    const { client: api, posted } = client({ verb: { status: 200, body: { ok: true, message: "policy updated" } } });
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.type(await screen.findByLabelText("tps"), "40");
    await userEvent.click(screen.getByLabelText("clear daily quota"));
    await userEvent.selectOptions(screen.getByLabelText("priority"), "High");

    await userEvent.click(screen.getByRole("button", { name: "throttle" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm throttle" });
    expect(dialog).toHaveTextContent("40 tps, no daily quota, priority High");
    await userEvent.click(within(dialog).getByRole("button", { name: "throttle" }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0].url).toContain(`/goldpath/admin/campaign/${campaign().id}/throttle`);
    // maxInFlight and the window are untouched, so they are ABSENT — the server keeps them.
    expect(JSON.parse(String(posted[0].body))).toEqual({ tps: 40, clearDailyQuota: true, priority: "High" });
  });

  it("the verb's answer OUTLIVES the buttons that produced it", async () => {
    // Pausing moves the campaign out of the live set, so pause/abort unmount on refresh.
    let state = "Running";
    const fetcher = (async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" } });
      if (init?.method === "POST") {
        state = "Paused";
        return json({ ok: true, message: "paused — in-flight items drain" });
      }

      if (url.includes("/failures") || url.includes("/audit")) return json([]);
      if (url.includes("/campaign/?")) return json([campaign({ state })]);
      return json(campaign({ state }));
    }) as typeof fetch;

    render(<CampaignPanel client={new AdminClient({ fetcher })} />);
    await open();
    await userEvent.click(await screen.findByRole("button", { name: "pause" }));
    await userEvent.click(within(screen.getByRole("alertdialog")).getByRole("button", { name: "pause" }));

    await waitFor(() => expect(screen.queryByRole("button", { name: "pause" })).toBeNull());
    expect(screen.getByText("paused — in-flight items drain")).toBeInTheDocument();
  });

  it("a refusal from the pacer surfaces verbatim", async () => {
    const { client: api } = client({
      verb: { status: 400, body: { ok: false, message: "the campaign is already Completed — nothing to pause" } },
    });
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.click(await screen.findByRole("button", { name: "pause" }));
    await userEvent.click(within(screen.getByRole("alertdialog")).getByRole("button", { name: "pause" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("already Completed");
  });

  it("failed items point at the ONE repair home instead of growing a second one", async () => {
    const { client: api } = client({ failures: [{ seq: 42, error: "carrier rejected", completedAt: "2026-07-27T08:00:00Z" }] });
    render(<CampaignPanel client={api} />);

    await open();
    const detail = await screen.findByTestId("campaign-detail");
    expect(detail).toHaveTextContent("carrier rejected");
    expect(detail).toHaveTextContent("replay these items from the run console");
    expect(screen.queryByRole("button", { name: /replay/ })).toBeNull();
  });

  it("shows the verb log the server recorded", async () => {
    const { client: api } = client({
      audit: [{ id: 1, at: "2026-07-27T07:00:00Z", actor: "ops@example.com", action: "throttle", campaignId: campaign().id, detail: "tps 10 → 25" }],
    });
    render(<CampaignPanel client={api} />);

    await open();
    const detail = await screen.findByTestId("campaign-detail");
    expect(detail).toHaveTextContent("throttle");
    expect(detail).toHaveTextContent("tps 10 → 25");
  });

  it("a list that will not load says so instead of showing an empty governor", async () => {
    const fetcher = (async () => new Response("", { status: 503 })) as typeof fetch;
    render(<CampaignPanel client={new AdminClient({ fetcher })} />);

    expect(await screen.findByRole("alert")).toBeInTheDocument();
  });

  it("refresh re-reads the list AND the open campaign — numbers move under a governor", async () => {
    let released = 100;
    const fetcher = (async (input: RequestInfo | URL) => {
      const url = String(input);
      const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" } });
      if (url.includes("/failures") || url.includes("/audit")) return json([]);
      released += 50;
      if (url.includes("/campaign/?")) return json([campaign({ releasedThrough: released })]);
      return json(campaign({ releasedThrough: released }));
    }) as typeof fetch;

    render(<CampaignPanel client={new AdminClient({ fetcher })} />);
    await open();
    await screen.findByTestId("campaign-detail");
    const before = screen.getByTestId("campaign-detail").textContent;

    await userEvent.click(screen.getByRole("button", { name: "Refresh" }));

    await waitFor(() => expect(screen.getByTestId("campaign-detail").textContent).not.toBe(before));
  });

  it("a verb that never reached the server is NOT reported as applied", async () => {
    const { client: api } = client({ verb: { status: 503, body: {} } });
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.click(await screen.findByRole("button", { name: "pause" }));
    await userEvent.click(within(screen.getByRole("alertdialog")).getByRole("button", { name: "pause" }));

    expect(await screen.findByText(/did not reach the server — it may not have been applied/)).toBeInTheDocument();
  });

  it("a campaign with no window releases around the clock, and says exactly that", async () => {
    const always = campaign({ windowStart: null, windowEnd: null, dailyQuota: null });
    const { client: api } = client({ detail: always, list: [always] });
    render(<CampaignPanel client={api} />);

    await open();
    const detail = await screen.findByTestId("campaign-detail");
    expect(detail).toHaveTextContent("around the clock");
    expect(detail).toHaveTextContent("Daily quotanone");
  });
});

describe("the campaign governor's remaining doors", () => {
  it("a paused campaign resumes through the frozen route", async () => {
    const paused = campaign({ state: "Paused" });
    const { client: api, posted } = client({ detail: paused, list: [paused], verb: { status: 200, body: { ok: true, message: "resumed" } } });
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.click(await screen.findByRole("button", { name: "resume" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm resume" });
    expect(dialog).toHaveTextContent("Release continues under the policy below");
    await userEvent.click(within(dialog).getByRole("button", { name: "resume" }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0].url).toContain(`/goldpath/admin/campaign/${paused.id}/resume`);
    expect(await screen.findByText("resumed")).toBeInTheDocument();
  });

  it("a paused campaign can still be aborted, and the reason travels", async () => {
    const paused = campaign({ state: "Paused" });
    const { client: api, posted } = client({ detail: paused, list: [paused] });
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.click(await screen.findByRole("button", { name: "abort" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm abort" });
    await userEvent.type(within(dialog).getByLabelText("reason (required)"), "budget pulled");
    await userEvent.click(within(dialog).getByRole("button", { name: "abort" }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0].url).toContain(`/goldpath/admin/campaign/${paused.id}/abort`);
    expect(JSON.parse(String(posted[0].body))).toEqual({ reason: "budget pulled" });
  });

  it("every dial of the throttle form reaches the confirm line and the body — and a cleared form resets", async () => {
    const { client: api, posted } = client({ verb: { status: 200, body: { ok: true, message: "policy updated" } } });
    render(<CampaignPanel client={api} />);

    await open();
    await userEvent.type(await screen.findByLabelText("daily quota"), "900");
    await userEvent.type(screen.getByLabelText("max in-flight"), "12");
    await userEvent.type(screen.getByLabelText("max attempts"), "3");
    await userEvent.type(screen.getByLabelText("window start"), "08:30");
    await userEvent.type(screen.getByLabelText("window end"), "18:00");
    await userEvent.type(screen.getByLabelText("time zone"), "Europe/Berlin");
    await userEvent.type(screen.getByLabelText("end date"), "2026-12-31");
    // A day ticked and unticked again is NOT excluded; only what stays ticked travels.
    await userEvent.click(screen.getByLabelText("Sat"));
    await userEvent.click(screen.getByLabelText("Sun"));
    await userEvent.click(screen.getByLabelText("Sat"));
    await userEvent.click(screen.getByLabelText("clear window"));
    await userEvent.click(screen.getByLabelText("clear excluded days"));
    await userEvent.click(screen.getByLabelText("clear end date"));

    await userEvent.click(screen.getByRole("button", { name: "throttle" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm throttle" });
    expect(dialog).toHaveTextContent(
      "daily quota 900, max in-flight 12, window 08:30–18:00, time zone Europe/Berlin, no window (release around the clock), " +
        "excluded days Sunday, end date 2026-12-31, 3 attempts per item, no excluded days, no end date",
    );
    await userEvent.click(within(dialog).getByRole("button", { name: "throttle" }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(JSON.parse(String(posted[0].body))).toEqual({
      dailyQuota: 900,
      maxInFlight: 12,
      maxAttempts: 3,
      windowStart: "08:30",
      windowEnd: "18:00",
      timeZoneId: "Europe/Berlin",
      clearWindow: true,
      excludedDays: ["Sunday"],
      endDate: "2026-12-31",
      clearExcludedDays: true,
      clearEndDate: true,
    });
    // Applied: the draft empties, so nothing is left to throttle.
    await waitFor(() => expect(screen.queryByRole("button", { name: "throttle" })).toBeNull());
    expect(screen.getByLabelText("daily quota")).toHaveValue(null);
  });

  it("the confirm line marks the open end of a half-given window", () => {
    expect(describeThrottle({ windowStart: "08:00" })).toBe("window 08:00–…");
    expect(describeThrottle({ windowEnd: "17:00" })).toBe("window …–17:00");
  });

  it("unticking a state and clearing the facet each re-read the list without it", async () => {
    const seen: string[] = [];
    const fetcher = (async (input: RequestInfo | URL) => {
      seen.push(String(input));
      return new Response(JSON.stringify([]), { status: 200, headers: { "content-type": "application/json" } });
    }) as typeof fetch;
    render(<CampaignPanel client={new AdminClient({ fetcher })} />);
    const lists = () => seen.filter((url) => url.includes("/campaign/?"));

    await userEvent.click(await screen.findByRole("button", { name: /State/ }));
    await userEvent.click(await screen.findByRole("menuitemcheckbox", { name: /Running/ }));
    await userEvent.click(await screen.findByRole("menuitemcheckbox", { name: /Paused/ }));
    await waitFor(() => expect(lists().at(-1)).toContain("state=Paused"));

    // Unticked, Running leaves the query; Paused stays.
    await userEvent.click(screen.getByRole("menuitemcheckbox", { name: /Running/ }));
    await waitFor(() => expect(lists().at(-1)).not.toContain("state=Running"));
    expect(lists().at(-1)).toContain("state=Paused");

    await userEvent.click(screen.getByRole("menuitem", { name: "clear" }));
    await waitFor(() => expect(lists().at(-1)).not.toContain("state="));
  });

  it("closing the sheet lets go of the campaign", async () => {
    const { client: api } = client();
    render(<CampaignPanel client={api} />);

    await open();
    await screen.findByTestId("campaign-detail");
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(screen.queryByTestId("sheet")).toBeNull());
  });

  it("a campaign that will not open says which one, instead of an empty sheet", async () => {
    const fetcher = (async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/campaign/?")) {
        return new Response(JSON.stringify([campaign()]), { status: 200, headers: { "content-type": "application/json" } });
      }
      return new Response("", { status: 500 });
    }) as typeof fetch;
    render(<CampaignPanel client={new AdminClient({ fetcher })} />);

    await open();
    expect(await screen.findByText(`campaign ${campaign().id} could not be opened`)).toBeInTheDocument();
    expect(screen.queryByTestId("campaign-detail")).toBeNull();
  });
});

describe("R3.6: auto-suspend and the Suspended state in the governor (S-OPS-03)", () => {
  const draft = { ...emptyDraft };
  const reason = "failure ratio 0.52 ≥ 0.30 over 400 outcomes since 10:42:05Z (minimum sample 100); most frequent code TIMEOUT (61%)";
  const suspended = (over: Partial<CampaignInfo> = {}) =>
    campaign({
      state: "Suspended",
      suspendOnFailureRatio: 0.3,
      suspendWindow: 1000,
      suspendMinSample: 100,
      suspendedReason: reason,
      failureRatioNow: 0.52,
      ...over,
    });

  it("the suspension policy travels only when typed, and turning it off wins over a typed ratio", () => {
    expect(toThrottle({ ...draft, suspendOnFailureRatio: "0.3", suspendWindow: "500", suspendMinSample: "50" }))
      .toEqual({ suspendOnFailureRatio: 0.3, suspendWindow: 500, suspendMinSample: 50 });
    expect(toThrottle({ ...draft, clearSuspendOnFailureRatio: true })).toEqual({ clearSuspendOnFailureRatio: true });
    expect(toThrottle({ ...draft, suspendOnFailureRatio: "0.3", clearSuspendOnFailureRatio: true })).toEqual({ clearSuspendOnFailureRatio: true });
    expect(describeThrottle({ suspendOnFailureRatio: 0.3, suspendWindow: 500, suspendMinSample: 50 }))
      .toBe("suspend at failure ratio 0.3 (the window restarts if it was off), suspend window 500 outcomes, minimum sample 50 outcomes");
    expect(describeThrottle({ clearSuspendOnFailureRatio: true })).toBe("no auto-suspend");
  });

  it("a ratio outside (0, 1], or one that is not a number, is named before anything is sent", () => {
    const current = { suspendWindow: 1000, suspendMinSample: 100 };
    expect(suspendProblem(draft, current)).toBeNull();
    for (const ok of ["0.3", "1", "1.0", ".25", "0.001", " 0.5 "]) {
      expect(suspendProblem({ ...draft, suspendOnFailureRatio: ok }, current)).toBeNull();
    }
    // "0,3" is a tr-TR decimal comma: Number() reads it as NaN, which JSON sends as null — the server's "keep".
    for (const bad of ["0", "0.0", "1.01", "2", "-0.1", "0,3", "abc", ".", "1e-1", "Infinity", "NaN", "0x1"]) {
      expect(suspendProblem({ ...draft, suspendOnFailureRatio: bad }, current)).toContain(`'${bad.trim()}' is not a number in (0, 1]`);
    }
    // Turning auto-suspend off makes the typed ratio irrelevant: nothing of it is sent.
    expect(suspendProblem({ ...draft, suspendOnFailureRatio: "7", clearSuspendOnFailureRatio: true }, current)).toBeNull();
  });

  it("the window and the sample are whole numbers of at least one, and the sample fits the window it will have", () => {
    const current = { suspendWindow: 1000, suspendMinSample: 100 };
    for (const bad of ["0", "-5", "1.5", "1,5", "ten", "2147483648"]) {
      expect(suspendProblem({ ...draft, suspendWindow: bad }, current)).toContain(`suspend window '${bad}' is not a whole number`);
      expect(suspendProblem({ ...draft, suspendMinSample: bad }, current)).toContain(`minimum sample '${bad}' is not a whole number`);
    }
    // Against the campaign's current window and sample, and against each other when both are typed.
    expect(suspendProblem({ ...draft, suspendMinSample: "1001" }, current)).toContain("minimum sample 1001 is larger than the window 1000");
    expect(suspendProblem({ ...draft, suspendWindow: "99" }, current)).toContain("minimum sample 100 is larger than the window 99");
    expect(suspendProblem({ ...draft, suspendWindow: "99", suspendMinSample: "99" }, current)).toBeNull();
    expect(suspendProblem({ ...draft, suspendWindow: "2000", suspendMinSample: "1500" }, current)).toBeNull();
    expect(suspendProblem({ ...draft, suspendMinSample: "1000" }, current)).toBeNull();
    // A server that predates R3.6 reports no window: only the typed values are judged.
    expect(suspendProblem({ ...draft, suspendMinSample: "5000" }, {})).toBeNull();
  });

  it("the policy and the live ratio in words — off, on, an empty window, and a server that predates them", () => {
    expect(suspendPolicy(campaign({ suspendOnFailureRatio: null, suspendWindow: 1000, suspendMinSample: 100 })))
      .toBe("off (failures are counted over a window of 1000 outcomes, but never suspend)");
    expect(suspendPolicy(suspended())).toBe("at a failure ratio of 0.3 or more, over a window of 1000 outcomes once it holds 100");
    expect(suspendPolicy(campaign())).toBeNull();
    expect(failureRatioNow(suspended())).toBe("52.0% of the current window's outcomes failed · suspends at 30.0%");
    expect(failureRatioNow(campaign({ suspendWindow: 1000, failureRatioNow: 0.125 }))).toBe("12.5% of the current window's outcomes failed");
    expect(failureRatioNow(campaign({ suspendWindow: 1000, failureRatioNow: null }))).toBe("no outcome in the current window yet");
    expect(failureRatioNow(campaign())).toBeNull();
  });

  it("Suspended is a state to filter by, in the pacer's order after Paused", async () => {
    const seen: string[] = [];
    const fetcher = (async (input: RequestInfo | URL) => {
      seen.push(String(input));
      return new Response(JSON.stringify([]), { status: 200, headers: { "content-type": "application/json" } });
    }) as typeof fetch;
    render(<CampaignPanel client={new AdminClient({ fetcher })} />);

    await userEvent.click(await screen.findByRole("button", { name: /State/ }));
    const names = (await screen.findAllByRole("menuitemcheckbox")).map((item) => item.textContent ?? "");
    expect(names.findIndex((n) => n.includes("Suspended"))).toBe(names.findIndex((n) => n.includes("Paused")) + 1);
    await userEvent.click(screen.getByRole("menuitemcheckbox", { name: /Suspended/ }));
    await userEvent.keyboard("{Escape}");
    await waitFor(() => expect(seen.some((url) => url.includes("state=Suspended"))).toBe(true));
  });

  it("a suspended campaign says why in the pacer's words, shows the live ratio, and is badged as a danger", async () => {
    const detail = suspended();
    const { client: api } = client({ list: [detail], detail });
    render(<CampaignPanel client={api} />);

    await open();
    const banner = await screen.findByTestId("campaign-suspended");
    expect(banner).toHaveTextContent(`Suspended by the pacer: ${reason}`);
    expect(banner).toHaveTextContent("Check the target system, lower the rate if it needs it, then resume — or abort.");
    expect(screen.getByText("52.0% of the current window's outcomes failed · suspends at 30.0%")).toBeInTheDocument();
    expect(screen.getByText("at a failure ratio of 0.3 or more, over a window of 1000 outcomes once it holds 100")).toBeInTheDocument();
    const detailBadge = within(screen.getByTestId("campaign-detail")).getByText("Suspended");
    expect(detailBadge).toHaveAttribute("data-tone", "danger");
  });

  it("a suspended campaign with no recorded reason still says it was the pacer", async () => {
    const detail = suspended({ suspendedReason: null });
    const { client: api } = client({ list: [detail], detail });
    render(<CampaignPanel client={api} />);

    await open();
    expect(await screen.findByTestId("campaign-suspended")).toHaveTextContent(
      "Suspended by the pacer: the failure ratio crossed its threshold (no reason recorded).",
    );
  });

  it("a running or paused campaign carries no suspension banner", async () => {
    for (const state of ["Running", "Paused"]) {
      const detail = campaign({ state, suspendOnFailureRatio: 0.3, suspendWindow: 1000, suspendMinSample: 100, failureRatioNow: 0.1 });
      const { client: api } = client({ list: [detail], detail });
      const { unmount } = render(<CampaignPanel client={api} />);
      await open();
      await screen.findByTestId("campaign-detail");
      expect(screen.queryByTestId("campaign-suspended")).toBeNull();
      unmount();
    }
  });

  it("a suspended campaign offers resume and abort — never pause — and resumes through the frozen route", async () => {
    const detail = suspended();
    const { client: api, posted } = client({ list: [detail], detail, verb: { status: 200, body: { ok: true, message: "resumed" } } });
    render(<CampaignPanel client={api} />);

    await open();
    expect(await screen.findByRole("button", { name: "abort" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "pause" })).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "resume" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm resume" });
    expect(dialog).toHaveTextContent("The failure-ratio window restarts, so the failures that suspended it cannot suspend it again");
    await userEvent.click(within(dialog).getByRole("button", { name: "resume" }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0].url).toContain(`/goldpath/admin/campaign/${detail.id}/resume`);
    expect(await screen.findByText("resumed")).toBeInTheDocument();
  });

  it("a suspended campaign can be throttled before it resumes: the rate and the suspension policy travel, nothing else", async () => {
    const detail = suspended();
    const { client: api, posted } = client({ list: [detail], detail, verb: { status: 200, body: { ok: true, message: "policy updated" } } });
    render(<CampaignPanel client={api} />);

    await open();
    const ratio = await screen.findByLabelText("suspend at failure ratio");
    expect(ratio.closest("label")).toHaveTextContent("(now 0.3)");
    expect(screen.getByLabelText("suspend window").closest("label")).toHaveTextContent("(now 1000 outcomes)");
    expect(screen.getByLabelText("minimum sample").closest("label")).toHaveTextContent("(now 100 outcomes)");
    await userEvent.type(screen.getByLabelText("tps"), "5");
    await userEvent.type(ratio, "0.5");
    await userEvent.type(screen.getByLabelText("minimum sample"), "200");

    await userEvent.click(screen.getByRole("button", { name: "throttle" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm throttle" });
    expect(dialog).toHaveTextContent("5 tps, suspend at failure ratio 0.5 (the window restarts if it was off), minimum sample 200 outcomes");
    await userEvent.click(within(dialog).getByRole("button", { name: "throttle" }));
    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0].url).toContain(`/goldpath/admin/campaign/${detail.id}/throttle`);
    expect(JSON.parse(String(posted[0].body))).toEqual({ tps: 5, suspendOnFailureRatio: 0.5, suspendMinSample: 200 });
  });

  it("turning auto-suspend off is offered only while a ratio is set, and posts the clear alone", async () => {
    const detail = campaign({ suspendOnFailureRatio: 0.3, suspendWindow: 1000, suspendMinSample: 100, failureRatioNow: 0.1 });
    const { client: api, posted } = client({ list: [detail], detail, verb: { status: 200, body: { ok: true, message: "policy updated" } } });
    const { unmount } = render(<CampaignPanel client={api} />);

    await open();
    await userEvent.type(await screen.findByLabelText("suspend at failure ratio"), "0.9");
    await userEvent.click(screen.getByLabelText("turn auto-suspend off"));
    await userEvent.click(screen.getByRole("button", { name: "throttle" }));
    const dialog = screen.getByRole("alertdialog", { name: "confirm throttle" });
    expect(dialog).toHaveTextContent("no auto-suspend");
    expect(dialog).not.toHaveTextContent("0.9");
    await userEvent.click(within(dialog).getByRole("button", { name: "throttle" }));
    await waitFor(() => expect(posted).toHaveLength(1));
    expect(JSON.parse(String(posted[0].body))).toEqual({ clearSuspendOnFailureRatio: true });
    unmount();

    const off = campaign({ suspendOnFailureRatio: null, suspendWindow: 1000, suspendMinSample: 100 });
    const second = client({ list: [off], detail: off });
    render(<CampaignPanel client={second.client} />);
    await open();
    expect(await screen.findByLabelText("suspend at failure ratio")).toBeInTheDocument();
    expect(screen.queryByLabelText("turn auto-suspend off")).toBeNull();
  });

  it("a ratio the server would refuse, or a tr-TR decimal comma, is named and nothing can be sent", async () => {
    const detail = suspended();
    const { client: api, posted } = client({ list: [detail], detail });
    render(<CampaignPanel client={api} />);

    await open();
    const ratio = await screen.findByLabelText("suspend at failure ratio");
    // A number box hands back "" for what it cannot read ("0,3" here), which is "keep": the box is empty, not a NaN.
    // suspendProblem refuses the comma itself for any input that does deliver it (the unit test above).
    await userEvent.type(ratio, "0,3");
    expect((ratio as HTMLInputElement).value).not.toBe("0,3");
    for (const bad of ["1.5", "-0.2", "0"]) {
      await userEvent.clear(ratio);
      await userEvent.type(ratio, bad);
      expect(await screen.findByText(`The failure ratio '${bad}' is not a number in (0, 1]`, { exact: false })).toHaveAttribute("role", "alert");
      expect(screen.queryByRole("button", { name: "throttle" })).toBeNull();
    }
    await userEvent.clear(ratio);
    await userEvent.type(screen.getByLabelText("minimum sample"), "5000");
    expect(await screen.findByText("minimum sample 5000 is larger than the window 1000", { exact: false })).toHaveAttribute("role", "alert");
    expect(screen.queryByRole("button", { name: "throttle" })).toBeNull();
    expect(posted).toHaveLength(0);
  });

  it("a running campaign shows its suspension policy and the live ratio beside the other numbers", async () => {
    const detail = campaign({ suspendOnFailureRatio: null, suspendWindow: 1000, suspendMinSample: 100, failureRatioNow: null });
    const { client: api } = client({ list: [detail], detail });
    render(<CampaignPanel client={api} />);

    await open();
    expect(await screen.findByText("off (failures are counted over a window of 1000 outcomes, but never suspend)")).toBeInTheDocument();
    expect(screen.getByText("no outcome in the current window yet")).toBeInTheDocument();
  });

  it("a server that predates auto-suspend shows neither the rows nor the boxes — never an invented 'off'", async () => {
    const { client: api } = client();
    render(<CampaignPanel client={api} />);

    await open();
    await screen.findByLabelText("tps");
    expect(screen.queryByText("Auto-suspend")).toBeNull();
    expect(screen.queryByText("Failure ratio now")).toBeNull();
    expect(screen.queryByLabelText("suspend at failure ratio")).toBeNull();
  });
});
