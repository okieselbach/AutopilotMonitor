import type { HubConnection } from "@microsoft/signalr";

/** The transport a live connection runs on. WebSockets is the normal case; the others are fallbacks. */
export type SignalRTransport = "WebSockets" | "ServerSentEvents" | "LongPolling" | "Unknown";

// The negotiated transport is not exposed by the public API. Sniff the internal transport
// object's fields instead of constructor.name, which production minification mangles;
// property names survive because bundlers do not mangle them. Verified against
// @microsoft/signalr 10.x internals.
export function getTransportName(conn: HubConnection): SignalRTransport {
  const transport = (conn as unknown as {
    connection?: { transport?: Record<string, unknown> };
  }).connection?.transport;
  if (!transport) return "Unknown";
  if ("_webSocketConstructor" in transport || "_webSocket" in transport) return "WebSockets";
  if ("_eventSource" in transport) return "ServerSentEvents";
  if ("_pollAbort" in transport) return "LongPolling";
  return "Unknown";
}
