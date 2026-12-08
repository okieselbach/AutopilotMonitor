import { describe, expect, it } from "vitest";
// The client's own error classes, imported from the file that defines them (the package index does
// not re-export the last three): a library update that renames them fails here, not in production.
import {
  AggregateErrors,
  FailedToNegotiateWithServerError,
  FailedToStartTransportError,
  HttpError,
} from "@microsoft/signalr/dist/esm/Errors";
import { HttpTransportType } from "@microsoft/signalr";
import { classifyStartError } from "../signalrStartError";

/**
 * signalr_connection_failed reports where the last start attempt failed: a failed negotiate call
 * (host blocked, or the API refused), every transport failing (WebSockets and the fallbacks blocked),
 * or anything else.
 */
describe("classifyStartError", () => {
  it("reads a failed negotiate call as negotiate", () => {
    const error = new FailedToNegotiateWithServerError("Failed to complete negotiation with the server: Error: Failed to fetch");
    expect(classifyStartError(error)).toBe("negotiate");
  });

  it("reads every transport failing as transport", () => {
    const inner = [
      new FailedToStartTransportError("WebSockets failed: Error: WebSocket failed to connect.", HttpTransportType.WebSockets),
      new FailedToStartTransportError("LongPolling failed: Error: Not Found", HttpTransportType.LongPolling),
    ];
    const error = new AggregateErrors("Unable to connect to the server with any of the available transports.", inner);
    expect(classifyStartError(error)).toBe("transport");
  });

  it("reads a single failed transport as transport", () => {
    const error = new FailedToStartTransportError("WebSockets failed", HttpTransportType.WebSockets);
    expect(classifyStartError(error)).toBe("transport");
  });

  it("reads anything else as other", () => {
    expect(classifyStartError(new HttpError("Unauthorized", 401))).toBe("other");
    expect(classifyStartError(new Error("Server timeout elapsed without receiving a message from the server."))).toBe("other");
    expect(classifyStartError("boom")).toBe("other");
    expect(classifyStartError(undefined)).toBe("other");
    expect(classifyStartError(null)).toBe("other");
  });
});
