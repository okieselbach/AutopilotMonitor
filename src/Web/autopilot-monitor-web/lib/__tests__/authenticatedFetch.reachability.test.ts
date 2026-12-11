import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { authenticatedFetch } from "../authenticatedFetch";

vi.mock("../appInsights", () => ({ trackEvent: vi.fn() }));

/** The store's side of watchApiCall, recorded: what each attempt reported about the API address. */
const reports = vi.hoisted(() => [] as string[]);

vi.mock("../apiReachability", () => ({
  watchApiCall: async (source: string, call: () => Promise<Response>, endedByCaller: () => boolean = () => false) => {
    try {
      const response = await call();
      reports.push(`${source}: answer ${response.status}`);
      return response;
    } catch (error) {
      reports.push(`${source}: ${endedByCaller() ? "ended by the caller" : "no answer"}`);
      throw error;
    }
  },
}));

const getToken = vi.fn();
const fetchMock = vi.fn();

beforeEach(() => {
  reports.length = 0;
  getToken.mockReset().mockResolvedValue("tok");
  fetchMock.mockReset();
  vi.stubGlobal("fetch", fetchMock);
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("authenticatedFetch reports whether the API address answered", () => {
  it("an answer of any status is an answer", async () => {
    fetchMock.mockResolvedValueOnce(new Response("{}", { status: 503 }));

    await authenticatedFetch("https://api/x", getToken);

    expect(reports).toEqual(["api_call: answer 503"]);
  });

  it("the 401 and its retry are two answers", async () => {
    fetchMock.mockResolvedValueOnce(new Response("{}", { status: 401 })).mockResolvedValueOnce(new Response("{}"));

    await authenticatedFetch("https://api/x", getToken);

    expect(reports).toEqual(["api_call: answer 401", "api_call: answer 200"]);
  });

  it("a call that ends without an answer is reported and still fails for its caller", async () => {
    const failure = new TypeError("Failed to fetch");
    fetchMock.mockRejectedValueOnce(failure);

    await expect(authenticatedFetch("https://api/x", getToken)).rejects.toBe(failure);

    expect(reports).toEqual(["api_call: no answer"]);
  });

  it("the default timeout counts as no answer", async () => {
    // No signal from the caller: the request carries the helper's own time limit.
    fetchMock.mockRejectedValueOnce(new DOMException("The operation timed out.", "TimeoutError"));

    await expect(authenticatedFetch("https://api/x", getToken)).rejects.toThrow("timed out");

    expect(reports).toEqual(["api_call: no answer"]);
    expect(fetchMock.mock.calls[0][1].signal).toBeInstanceOf(AbortSignal);
  });

  it("a call the caller's own signal ended is not held against the address", async () => {
    const caller = new AbortController();
    fetchMock.mockImplementationOnce(() => {
      caller.abort();
      return Promise.reject(new DOMException("The user aborted a request.", "AbortError"));
    });

    await expect(authenticatedFetch("https://api/x", getToken, { signal: caller.signal })).rejects.toThrow("aborted");

    expect(reports).toEqual(["api_call: ended by the caller"]);
  });

  it("a failure under a caller's signal that did not fire is no answer", async () => {
    const caller = new AbortController();
    fetchMock.mockRejectedValueOnce(new TypeError("Failed to fetch"));

    await expect(authenticatedFetch("https://api/x", getToken, { signal: caller.signal })).rejects.toThrow("Failed to fetch");

    expect(reports).toEqual(["api_call: no answer"]);
  });

  it("a retry that ends without an answer is reported too", async () => {
    fetchMock.mockResolvedValueOnce(new Response("{}", { status: 401 })).mockRejectedValueOnce(new TypeError("Failed to fetch"));

    await expect(authenticatedFetch("https://api/x", getToken)).rejects.toThrow("Failed to fetch");

    expect(reports).toEqual(["api_call: answer 401", "api_call: no answer"]);
  });
});
