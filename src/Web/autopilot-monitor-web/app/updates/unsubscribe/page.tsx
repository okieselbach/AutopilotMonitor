"use client";

import { unsubscribeEmailUpdates } from "@/lib/emailUpdatesApi";
import { UnsubscribeCard, useLinkAction } from "../linkPages";

/** The unsubscribe link in every update mail: /updates/unsubscribe/#t=<token>. */
export default function UnsubscribeEmailUpdatesPage() {
  return <UnsubscribeCard {...useLinkAction("t", "unsubscribe", unsubscribeEmailUpdates)} />;
}
