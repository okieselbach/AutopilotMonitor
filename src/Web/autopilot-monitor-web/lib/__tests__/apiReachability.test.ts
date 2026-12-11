import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { createApiReachability, pageWhileAccessUnconfirmed, RECHECK_AFTER_MS, type ApiReachability } from "../apiReachability";

const API = "https://api.example.test";
const DEVICE_API = "https://device-api.example.test";
const API_HEALTH = `${API}/api/health`;
const DEVICE_HEALTH = `${DEVICE_API}/api/health`;

/** The health route's own answer, as the backend writes it. */
const healthy = (): Response =>
  new Response(JSON.stringify({ status: "healthy", service: "Autopilot Monitor API", version: "1.5.0" }), {
    status: 200,
    headers: { "Content-Type": "application/json" },
  });

/** What fetch does when the network gives no HTTP answer the script may read. */
const noAnswer = (): Promise<Response> => Promise.reject(new TypeError("Failed to fetch"));

type Answer = () => Promise<Response> | Response;

/** One browser: what each health URL answers, and every request made. */
function browser(routes: Record<string, Answer>) {
  const requests: Array<{ url: string; init: RequestInit | undefined }> = [];
  vi.stubGlobal(
    "fetch",
    vi.fn((url: string, init?: RequestInit) => {
      requests.push({ url, init });
      const route = routes[url];
      if (!route) return Promise.reject(new Error(`unexpected request to ${url}`));
      return Promise.resolve().then(route);
    }),
  );
  return {
    routes,
    requests,
    asked: (url: string) => requests.filter((request) => request.url === url).length,
  };
}

/** A store with every state it went through. */
function watched(deviceApi: string | null = DEVICE_API) {
  const store = createApiReachability(API, deviceApi);
  const states: ApiReachability[] = [];
  store.subscribe(() => states.push(store.getSnapshot()));
  return { store, states, statuses: () => states.map((state) => state.status) };
}

/** Lets a running check finish: its requests are answered in microtasks. */
const settle = () => vi.advanceTimersByTimeAsync(0);

beforeEach(() => {
  vi.useFakeTimers();
  vi.stubGlobal("navigator", { onLine: true });
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe("a call without an HTTP answer starts a check of the health route", () => {
  it("starts reachable and asks nothing while calls get answers", () => {
    const net = browser({});
    const { store, states } = watched();

    store.noteAnswer();
    store.noteAnswer();

    expect(store.getSnapshot().status).toBe("reachable");
    expect(states).toEqual([]);
    expect(net.requests).toEqual([]);
  });

  it("the health route answers: one call was slow, the address is reachable", async () => {
    const net = browser({ [API_HEALTH]: healthy, [DEVICE_HEALTH]: healthy });
    const { store, statuses } = watched();

    store.noteNoAnswer("api_call");
    expect(store.getSnapshot().status).toBe("checking");
    await settle();

    expect(statuses()).toEqual(["checking", "reachable"]);
    expect(net.asked(API_HEALTH)).toBe(1);
  });

  it("asks anonymously, past the browser cache and with a limit of 8 seconds", async () => {
    const net = browser({ [API_HEALTH]: healthy, [DEVICE_HEALTH]: healthy });
    const limit = vi.spyOn(AbortSignal, "timeout");
    const { store } = watched();

    store.noteNoAnswer("api_call");
    await settle();

    const { init } = net.requests.find((request) => request.url === API_HEALTH)!;
    expect(init?.cache).toBe("no-store");
    expect(init?.signal).toBe(limit.mock.results[1].value);
    expect(limit.mock.calls).toEqual([[8_000], [8_000]]);
    expect(init?.headers).toBeUndefined();
    expect(init?.credentials).toBeUndefined();
    limit.mockRestore();
  });

  it("no answer from the health route either: unreachable, and the device API host answered", async () => {
    browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store, statuses } = watched();

    store.noteNoAnswer("auth_me");
    await settle();

    expect(statuses()).toEqual(["checking", "unreachable"]);
    expect(store.getSnapshot()).toEqual({ status: "unreachable", source: "auth_me", deviceHostAnswered: true });
  });

  it("no answer from either host", async () => {
    browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: noAnswer });
    const { store } = watched();

    store.noteNoAnswer("api_call");
    await settle();

    expect(store.getSnapshot()).toEqual({ status: "unreachable", source: "api_call", deviceHostAnswered: false });
  });

  it("a build without a second host asks only its own address and reports no comparison", async () => {
    const net = browser({ [API_HEALTH]: noAnswer });
    const { store } = watched(null);

    store.noteNoAnswer("api_call");
    await settle();

    expect(store.getSnapshot()).toEqual({ status: "unreachable", source: "api_call", deviceHostAnswered: null });
    expect(net.requests.map((request) => request.url)).toEqual([API_HEALTH]);
  });

  it("a reachable address does not wait for the device API host", async () => {
    // The comparison is for the report only: it never holds up the verdict that nothing is wrong.
    browser({ [API_HEALTH]: healthy, [DEVICE_HEALTH]: () => new Promise<Response>(() => {}) });
    const { store } = watched();

    store.noteNoAnswer("api_call");
    await settle();

    expect(store.getSnapshot().status).toBe("reachable");
  });
});

describe("what counts as the API's own answer", () => {
  const foreign: Array<[string, Answer]> = [
    ["a proxy's block page the script can read", () => new Response("<html>Blocked by policy</html>", { status: 200 })],
    ["a JSON page that is not the health answer", () => new Response(JSON.stringify({ blocked: true }), { status: 200 })],
    ["a JSON value that is no object", () => new Response("null", { status: 200 })],
    ["a refusal", () => new Response(JSON.stringify({ status: "blocked" }), { status: 403 })],
    ["a gateway error", () => new Response("", { status: 502 })],
  ];

  it.each(foreign)("%s is a foreign answer: unreachable", async (_name, answer) => {
    browser({ [API_HEALTH]: answer, [DEVICE_HEALTH]: healthy });
    const { store } = watched();

    store.noteNoAnswer("api_call");
    await settle();

    expect(store.getSnapshot().status).toBe("unreachable");
  });

  it("the health route's rate limit is the API answering: reachable", async () => {
    browser({ [API_HEALTH]: () => new Response(null, { status: 429 }), [DEVICE_HEALTH]: healthy });
    const { store } = watched();

    store.noteNoAnswer("api_call");
    await settle();

    expect(store.getSnapshot().status).toBe("reachable");
  });

  it("any status text of the health answer counts", async () => {
    browser({ [API_HEALTH]: () => new Response(JSON.stringify({ status: "degraded" })), [DEVICE_HEALTH]: healthy });
    const { store } = watched();

    store.noteNoAnswer("api_call");
    await settle();

    expect(store.getSnapshot().status).toBe("reachable");
  });
});

describe("a browser that is offline", () => {
  it("is not checked and shows no notice", async () => {
    vi.stubGlobal("navigator", { onLine: false });
    const net = browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: noAnswer });
    const { store, states } = watched();

    store.noteNoAnswer("api_call");
    await settle();

    expect(store.getSnapshot().status).toBe("reachable");
    expect(states).toEqual([]);
    expect(net.requests).toEqual([]);
  });

  it("is checked as soon as it is online again, without the wait between checks", async () => {
    vi.stubGlobal("navigator", { onLine: false });
    const net = browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store } = watched();
    store.noteNoAnswer("api_call");
    await settle();

    vi.stubGlobal("navigator", { onLine: true });
    store.noteNoAnswer("api_call");
    await settle();

    expect(store.getSnapshot().status).toBe("unreachable");
    expect(net.asked(API_HEALTH)).toBe(1);
  });

  it("keeps an unreachable address unreachable and asks again later", async () => {
    const net = browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store } = watched();
    store.noteNoAnswer("api_call");
    await settle();
    expect(store.getSnapshot().status).toBe("unreachable");

    // Offline when the repeated check is due: nothing is learned, nothing is asked.
    vi.stubGlobal("navigator", { onLine: false });
    await vi.advanceTimersByTimeAsync(RECHECK_AFTER_MS);
    expect(store.getSnapshot().status).toBe("unreachable");
    expect(net.asked(API_HEALTH)).toBe(1);

    // Online again and the network lets the address through: the next repeated check finds it.
    vi.stubGlobal("navigator", { onLine: true });
    net.routes[API_HEALTH] = healthy;
    await vi.advanceTimersByTimeAsync(RECHECK_AFTER_MS);
    expect(store.getSnapshot().status).toBe("reachable");
    expect(net.asked(API_HEALTH)).toBe(2);
  });
});

describe("back to reachable", () => {
  it("any API call that gets an answer ends the unreachable state and the repeated checks", async () => {
    const net = browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store, statuses } = watched();
    store.noteNoAnswer("api_call");
    await settle();

    store.noteAnswer();

    expect(statuses()).toEqual(["checking", "unreachable", "reachable"]);
    await vi.advanceTimersByTimeAsync(3 * RECHECK_AFTER_MS);
    expect(net.asked(API_HEALTH)).toBe(1);
  });

  it("an answer that arrives while the check runs wins over what the check sees", async () => {
    let failCheck!: (reason: unknown) => void;
    browser({
      [API_HEALTH]: () => new Promise<Response>((_resolve, reject) => (failCheck = reject)),
      [DEVICE_HEALTH]: healthy,
    });
    const { store, statuses } = watched();
    store.noteNoAnswer("api_call");
    await settle();
    expect(store.getSnapshot().status).toBe("checking");

    store.noteAnswer();
    failCheck(new TypeError("Failed to fetch"));
    await settle();

    expect(statuses()).toEqual(["checking", "reachable"]);
    // And no repeated check stays behind for an address that answers.
    await vi.advanceTimersByTimeAsync(3 * RECHECK_AFTER_MS);
    expect(store.getSnapshot().status).toBe("reachable");
  });

  it("an unreachable address is asked again on its own until it answers", async () => {
    const net = browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store, states } = watched();
    store.noteNoAnswer("auth_me");
    await settle();
    const reported = store.getSnapshot();

    // Still blocked: the state object stays the same one, so the notice does not appear a second time.
    await vi.advanceTimersByTimeAsync(RECHECK_AFTER_MS);
    await vi.advanceTimersByTimeAsync(RECHECK_AFTER_MS);
    expect(net.asked(API_HEALTH)).toBe(3);
    expect(store.getSnapshot()).toBe(reported);
    expect(states).toHaveLength(2);
    // The comparison belongs to the first report; the repeated checks ask only the API address.
    expect(net.asked(DEVICE_HEALTH)).toBe(1);

    net.routes[API_HEALTH] = healthy;
    await vi.advanceTimersByTimeAsync(RECHECK_AFTER_MS);
    expect(store.getSnapshot().status).toBe("reachable");

    // Reachable again: nothing more is asked.
    await vi.advanceTimersByTimeAsync(3 * RECHECK_AFTER_MS);
    expect(net.asked(API_HEALTH)).toBe(4);
  });

  it("the repeated check is not due before its time", async () => {
    const net = browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store } = watched();
    store.noteNoAnswer("api_call");
    await settle();

    await vi.advanceTimersByTimeAsync(RECHECK_AFTER_MS - 1);
    expect(net.asked(API_HEALTH)).toBe(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(net.asked(API_HEALTH)).toBe(2);
  });
});

describe("how often the address is asked", () => {
  it("waits 30 seconds between checks", () => {
    expect(RECHECK_AFTER_MS).toBe(30_000);
  });

  it("never two checks at a time", async () => {
    const net = browser({ [API_HEALTH]: healthy, [DEVICE_HEALTH]: healthy });
    const { store } = watched();

    store.noteNoAnswer("auth_me");
    store.noteNoAnswer("api_call");
    store.noteNoAnswer("api_call");
    await settle();

    expect(net.asked(API_HEALTH)).toBe(1);
  });

  it("calls that keep failing start no further check until the wait is over", async () => {
    const net = browser({ [API_HEALTH]: healthy, [DEVICE_HEALTH]: healthy });
    const { store } = watched();
    store.noteNoAnswer("api_call");
    await settle();

    await vi.advanceTimersByTimeAsync(RECHECK_AFTER_MS - 1);
    store.noteNoAnswer("api_call");
    await settle();
    expect(net.asked(API_HEALTH)).toBe(1);

    await vi.advanceTimersByTimeAsync(1);
    store.noteNoAnswer("api_call");
    await settle();
    expect(net.asked(API_HEALTH)).toBe(2);
  });

  it("keeps the first report when failing calls continue while unreachable", async () => {
    browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store } = watched();
    store.noteNoAnswer("auth_me");
    await settle();

    await vi.advanceTimersByTimeAsync(RECHECK_AFTER_MS);
    store.noteNoAnswer("api_call");
    await settle();

    expect(store.getSnapshot()).toEqual({ status: "unreachable", source: "auth_me", deviceHostAnswered: true });
  });
});

describe("Try again", () => {
  it("asks at once, also within the wait, and says that the address is still unreachable", async () => {
    const net = browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store } = watched();
    store.noteNoAnswer("api_call");
    await settle();

    const answered = store.checkNow();
    await settle();

    await expect(answered).resolves.toBe(false);
    expect(net.asked(API_HEALTH)).toBe(2);
    expect(store.getSnapshot().status).toBe("unreachable");
    // The repeated checks go on from this check, not from the first one.
    await vi.advanceTimersByTimeAsync(RECHECK_AFTER_MS - 1);
    expect(net.asked(API_HEALTH)).toBe(2);
    await vi.advanceTimersByTimeAsync(1);
    expect(net.asked(API_HEALTH)).toBe(3);
  });

  it("says that the address answers again", async () => {
    const net = browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store } = watched();
    store.noteNoAnswer("api_call");
    await settle();

    net.routes[API_HEALTH] = healthy;
    const answered = store.checkNow();
    await settle();

    await expect(answered).resolves.toBe(true);
    expect(store.getSnapshot().status).toBe("reachable");
  });

  it("joins a check that is already running", async () => {
    const net = browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store } = watched();

    store.noteNoAnswer("api_call");
    const answered = store.checkNow();
    await settle();

    await expect(answered).resolves.toBe(false);
    expect(net.asked(API_HEALTH)).toBe(1);
  });

  it("says no while the browser is offline, and leaves the notice up", async () => {
    const net = browser({ [API_HEALTH]: noAnswer, [DEVICE_HEALTH]: healthy });
    const { store } = watched();
    store.noteNoAnswer("api_call");
    await settle();

    vi.stubGlobal("navigator", { onLine: false });
    const answered = store.checkNow();
    await settle();

    await expect(answered).resolves.toBe(false);
    expect(store.getSnapshot().status).toBe("unreachable");
    expect(net.asked(API_HEALTH)).toBe(1);
  });
});

describe("watchApiCall", () => {
  /** A fresh module per page load: the shared store lives as long as the page. */
  async function pageLoad() {
    vi.resetModules();
    return import("../apiReachability");
  }

  /** The module's own store calls the local default origin: no build variable is set under test. */
  const LOCAL_HEALTH = "http://localhost:7071/api/health";

  it("hands the answer through and asks nothing", async () => {
    const net = browser({ [LOCAL_HEALTH]: noAnswer });
    const { watchApiCall } = await pageLoad();
    const answer = new Response("{}", { status: 500 });

    await expect(watchApiCall("api_call", () => Promise.resolve(answer))).resolves.toBe(answer);
    await settle();

    expect(net.requests).toEqual([]);
  });

  it("a call without an answer starts the check and still fails for its caller", async () => {
    const net = browser({ [LOCAL_HEALTH]: noAnswer });
    const { watchApiCall } = await pageLoad();
    const failure = new TypeError("Failed to fetch");

    await expect(watchApiCall("api_call", () => Promise.reject(failure))).rejects.toBe(failure);
    await settle();

    // A local build has no second host: only its own address is asked.
    expect(net.requests.map((request) => request.url)).toEqual([LOCAL_HEALTH]);
  });

  it("a call its caller ended says nothing about the address", async () => {
    const net = browser({ [LOCAL_HEALTH]: noAnswer });
    const { watchApiCall } = await pageLoad();
    const aborted = new DOMException("The user aborted a request.", "AbortError");

    await expect(watchApiCall("api_call", () => Promise.reject(aborted), () => true)).rejects.toBe(aborted);
    await settle();

    expect(net.requests).toEqual([]);
  });

  it("an answered call ends the unreachable state", async () => {
    browser({ [LOCAL_HEALTH]: noAnswer });
    const { watchApiCall, recheckApiNow } = await pageLoad();
    await watchApiCall("auth_me", noAnswer).catch(() => undefined);
    await settle();
    // Still unreachable: the repeated check says no.
    const stillBlocked = recheckApiNow();
    await settle();
    await expect(stillBlocked).resolves.toBe(false);

    await watchApiCall("api_call", () => Promise.resolve(new Response("{}")));

    // Reachable again: with no check in flight and none due, nothing asks the health route any more.
    const net = browser({ [LOCAL_HEALTH]: noAnswer });
    await vi.advanceTimersByTimeAsync(3 * RECHECK_AFTER_MS);
    expect(net.requests).toEqual([]);
  });
});

describe("isAccessSettledNow", () => {
  /** A fresh module per page load: the shared store lives as long as the page. */
  async function pageLoad() {
    vi.resetModules();
    return import("../apiReachability");
  }

  const LOCAL_HEALTH = "http://localhost:7071/api/health";
  /** AuthContext's fallback to the token claims after a sign-in call without an answer. */
  const unread = { accessUnconfirmed: true };
  const confirmed = {};

  it("roles left unread by an unreachable address settle nothing, during the check and after it", async () => {
    let failCheck!: (reason: unknown) => void;
    browser({ [LOCAL_HEALTH]: () => new Promise<Response>((_resolve, reject) => (failCheck = reject)) });
    const { watchApiCall, isAccessSettledNow } = await pageLoad();
    expect(isAccessSettledNow(unread)).toBe(true);

    await watchApiCall("auth_me", noAnswer).catch(() => undefined);
    // The check runs: the claims fallback is all there is, and nothing may be decided from it yet.
    expect(isAccessSettledNow(unread)).toBe(false);

    failCheck(new TypeError("Failed to fetch"));
    await settle();
    expect(isAccessSettledNow(unread)).toBe(false);
  });

  it("is settled again as soon as the address answers", async () => {
    browser({ [LOCAL_HEALTH]: noAnswer });
    const { watchApiCall, isAccessSettledNow } = await pageLoad();
    await watchApiCall("auth_me", noAnswer).catch(() => undefined);
    await settle();
    expect(isAccessSettledNow(unread)).toBe(false);

    await watchApiCall("api_call", () => Promise.resolve(new Response("{}")));

    expect(isAccessSettledNow(unread)).toBe(true);
  });

  it("a reachable address leaves the fallback standing: the sign-in call alone was slow", async () => {
    browser({ [LOCAL_HEALTH]: healthy });
    const { watchApiCall, isAccessSettledNow } = await pageLoad();

    await watchApiCall("auth_me", noAnswer).catch(() => undefined);
    await settle();

    expect(isAccessSettledNow(unread)).toBe(true);
  });

  it("confirmed access and a signed-out browser are always settled", async () => {
    browser({ [LOCAL_HEALTH]: noAnswer });
    const { watchApiCall, isAccessSettledNow } = await pageLoad();
    await watchApiCall("api_call", noAnswer).catch(() => undefined);
    await settle();

    expect(isAccessSettledNow(confirmed)).toBe(true);
    expect(isAccessSettledNow({ accessUnconfirmed: false })).toBe(true);
    expect(isAccessSettledNow(null)).toBe(true);
  });
});

describe("pageWhileAccessUnconfirmed", () => {
  it.each([
    [false, "reachable", "page"],
    [false, "checking", "page"],
    [false, "unreachable", "page"],
    [true, "reachable", "page"],
    [true, "checking", "wait"],
    [true, "unreachable", "nothing"],
  ] as const)("access unconfirmed %s, address %s → %s", (accessUnconfirmed, status, expected) => {
    expect(pageWhileAccessUnconfirmed(accessUnconfirmed, status)).toBe(expected);
  });
});
