// Where a hub start failed, for the signalr_connection_failed telemetry. Read from the error the
// @microsoft/signalr client rejects start() with (verified against 10.x): a failed negotiate call
// (the API's /realtime/negotiate or the live-update service's own /client/negotiate) carries
// errorType "FailedToNegotiateWithServerError"; when every transport failed the client throws an
// AggregateErrors with one inner error per transport, a class the package does not export, so it
// is recognised by its innerErrors array. Anything else (handshake timeout, a closed connection)
// is "other".

export type SignalRStartStage = "negotiate" | "transport" | "other";

export function classifyStartError(error: unknown): SignalRStartStage {
  if (typeof error !== "object" || error === null) return "other";
  const { errorType, innerErrors } = error as { errorType?: unknown; innerErrors?: unknown };
  if (errorType === "FailedToNegotiateWithServerError") return "negotiate";
  if (Array.isArray(innerErrors) || errorType === "FailedToStartTransportError") return "transport";
  return "other";
}
