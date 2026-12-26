import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "../apiClient";
import { TokenExpiredError } from "../authenticatedFetch";
import { MAX_TRIES, RETRY_PAUSE_MS, retryCutOffCall } from "../retryCutOffCall";

/** What fetch rejects with when the network cut the call off. */
const cutOff = () => new TypeError("Failed to fetch");
const wanted = () => false;

/** Runs the call and records how it ended, so a rejection during a timer step is never unhandled. */
function start(call: () => Promise<string>, isObsolete: () => boolean = wanted) {
  const run: { value?: string; error?: unknown; ended: boolean } = { ended: false };
  retryCutOffCall(call, isObsolete).then(
    (value) => Object.assign(run, { value, ended: true }),
    (error: unknown) => Object.assign(run, { error, ended: true }),
  );
  return run;
}

const pause = () => vi.advanceTimersByTimeAsync(RETRY_PAUSE_MS);

/** The computer sleeps in the pause: the clock on the wall moves on, the timer fires after the wake-up. */
async function pauseWithSleep() {
  await vi.advanceTimersByTimeAsync(0); // the call has failed and the pause has begun
  vi.setSystemTime(Date.now() + 15 * 60_000);
  await pause();
}

beforeEach(() => {
  vi.useFakeTimers();
});

afterEach(() => {
  vi.useRealTimers();
});

describe("retryCutOffCall", () => {
  it("returns the first answer without a second call", async () => {
    const call = vi.fn().mockResolvedValue("list");
    const run = start(call);
    await vi.advanceTimersByTimeAsync(0);
    expect(run.value).toBe("list");
    expect(call).toHaveBeenCalledTimes(1);
  });

  it("a call cut off on wake-up is run again after the pause, and the caller never hears of it", async () => {
    const call = vi.fn().mockRejectedValueOnce(cutOff()).mockResolvedValue("list");
    const run = start(call);

    await vi.advanceTimersByTimeAsync(RETRY_PAUSE_MS - 1);
    expect(call).toHaveBeenCalledTimes(1);
    expect(run.ended).toBe(false);

    await vi.advanceTimersByTimeAsync(1);
    expect(call).toHaveBeenCalledTimes(2);
    expect(run.value).toBe("list");
  });

  it("an API that does not answer the second time either is reported right then", async () => {
    const second = cutOff();
    const call = vi.fn().mockRejectedValueOnce(cutOff()).mockRejectedValue(second);
    const run = start(call);
    await pause();
    expect(run.error).toBe(second);
    expect(call).toHaveBeenCalledTimes(2);
  });

  it.each([
    ["an HTTP error", new ApiError(500, "boom")],
    ["an expired sign-in", new TokenExpiredError()],
    ["the request timeout", new DOMException("signal timed out", "TimeoutError")],
  ])("%s is reported at once", async (_name, error) => {
    const call = vi.fn().mockRejectedValue(error);
    const run = start(call);
    await vi.advanceTimersByTimeAsync(0);
    expect(run.error).toBe(error);
    expect(call).toHaveBeenCalledTimes(1);
  });

  it("an HTTP error of the second call is reported as such", async () => {
    const refused = new ApiError(503, "busy");
    const run = start(vi.fn().mockRejectedValueOnce(cutOff()).mockRejectedValue(refused));
    await pause();
    expect(run.error).toBe(refused);
  });

  it("a computer that slept in the pause gets a full second try after the wake-up", async () => {
    const call = vi.fn().mockRejectedValueOnce(cutOff()).mockRejectedValueOnce(cutOff()).mockResolvedValue("list");
    const run = start(call);

    await pauseWithSleep();
    expect(call).toHaveBeenCalledTimes(2);
    expect(run.ended).toBe(false);

    await pause();
    expect(run.value).toBe("list");
    expect(call).toHaveBeenCalledTimes(3);
  });

  it("gives up on a computer that keeps going back to sleep", async () => {
    const call = vi.fn().mockRejectedValue(cutOff());
    const run = start(call);
    for (let wake = 0; wake < MAX_TRIES + 3; wake++) await pauseWithSleep();
    expect(call).toHaveBeenCalledTimes(MAX_TRIES);
    expect(run.error).toBeInstanceOf(TypeError);
  });

  it("does not call again when nobody needs the result any more", async () => {
    const first = cutOff();
    const call = vi.fn().mockRejectedValue(first);
    let obsolete = false;
    const run = start(call, () => obsolete);
    await vi.advanceTimersByTimeAsync(0);
    obsolete = true;
    await pause();
    expect(run.error).toBe(first);
    expect(call).toHaveBeenCalledTimes(1);
  });
});
