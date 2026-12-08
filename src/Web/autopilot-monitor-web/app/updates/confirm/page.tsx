"use client";

import { confirmEmailUpdates } from "@/lib/emailUpdatesApi";
import { ConfirmCard, useLinkAction } from "../linkPages";

/** The confirmation link of the double opt-in: /updates/confirm/#c=<code>. */
export default function ConfirmEmailUpdatesPage() {
  return <ConfirmCard {...useLinkAction("c", "confirm", confirmEmailUpdates)} />;
}
