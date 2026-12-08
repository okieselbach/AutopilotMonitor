"use client";

import { useState } from "react";
import { useLocationHash } from "@/hooks/useLocationHash";
import { trackEvent } from "@/lib/appInsights";
import { CONFIRMATION_HOURS, linkFailure, linkSecret, topicsNowGoTo, type LinkFailure } from "@/lib/emailUpdates";
import type { EmailUpdatesConfirmResponse, EmailUpdatesUnsubscribeResponse } from "@/lib/generated/wire-types.generated";

/**
 * The two pages behind the e-mail updates links, as in the approved mock (S1): one card, one green button, and
 * the page's own text for every outcome; the API's message is never shown.
 */

export type LinkOutcome<T> = { done: T } | { failure: LinkFailure };

export interface LinkAction<T> {
  /** undefined until the fragment is read (the static HTML), null when the link carries no secret. */
  secret: string | null | undefined;
  working: boolean;
  outcome: LinkOutcome<T> | null;
  run: () => void;
}

/** One call behind a link page's button, as its outcome; the telemetry records which outcome it was. */
export async function followLink<T>(page: string, call: () => Promise<T>): Promise<LinkOutcome<T>> {
  try {
    const done = await call();
    trackEvent("email_updates_link_used", { page, outcome: "done" });
    return { done };
  } catch (err: unknown) {
    const failure = linkFailure(err);
    trackEvent("email_updates_link_used", { page, outcome: failure });
    return { failure };
  }
}

/**
 * The one step a link page takes: read the secret from the fragment and post it only on the click. A refusal of
 * the link is final; too many requests or no answer can be tried again with the same button. An outcome belongs
 * to the secret it was fetched for, so a second link opened in the same tab (only the fragment changes, the page
 * does not load again) starts at its own button.
 */
export function useLinkAction<T>(key: "c" | "t", page: string, call: (secret: string) => Promise<T>): LinkAction<T> {
  const hash = useLocationHash();
  const secret = hash === null ? undefined : linkSecret(hash, key);
  const [working, setWorking] = useState(false);
  const [result, setResult] = useState<{ secret: string; outcome: LinkOutcome<T> } | null>(null);
  const outcome = result !== null && result.secret === secret ? result.outcome : null;

  const run = async () => {
    if (!secret || working) return;
    setWorking(true);
    try {
      setResult({ secret, outcome: await followLink(page, () => call(secret)) });
    } finally {
      setWorking(false);
    }
  };

  return { secret, working, outcome, run: () => void run() };
}

const TEXT = "text-sm text-gray-600";
const SMALL = "text-xs text-gray-500";
const BUTTON =
  "w-full px-4 py-3 bg-green-600 text-white rounded-lg hover:bg-green-700 transition-colors disabled:opacity-50 disabled:cursor-not-allowed font-medium";

function Card({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <div className="bg-white rounded-lg shadow p-5 space-y-4">
      <h1 className="text-lg font-semibold text-gray-900">{title}</h1>
      {children}
    </div>
  );
}

/** Where a signed-in person changes the subscription. */
function PortalPath() {
  return <span className="font-medium text-gray-700 whitespace-nowrap">Help (?) → E-mail updates</span>;
}

function Address({ value }: { value: string }) {
  return <span className="font-medium text-gray-900 break-all">{value}</span>;
}

function failureOf<T>(outcome: LinkOutcome<T> | null): LinkFailure | null {
  return outcome !== null && "failure" in outcome ? outcome.failure : null;
}

/** The step itself: what the click does, the button, and why it did not work when it can be tried again. */
function StepCard(props: {
  title: string;
  text: string;
  button: string;
  working: boolean;
  failure: LinkFailure | null;
  onClick: () => void;
  children?: React.ReactNode;
}) {
  return (
    <Card title={props.title}>
      <p className={TEXT}>{props.text}</p>
      {props.failure === "busy" && <p role="alert" className="text-sm text-red-700">Too many requests. Try again in a minute.</p>}
      {props.failure === "failed" && (
        <p role="alert" className="text-sm text-red-700">
          That didn&apos;t go through. Check the connection and try again.
        </p>
      )}
      <button type="button" onClick={props.onClick} disabled={props.working} className={BUTTON}>
        {props.button}
      </button>
      {props.children}
    </Card>
  );
}

export function ConfirmCard({ secret, working, outcome, run }: LinkAction<EmailUpdatesConfirmResponse>) {
  if (secret === undefined) return null;

  if (outcome !== null && "done" in outcome) {
    const { email, whatsNew, announcements } = outcome.done;
    return (
      <Card title="You're subscribed">
        <p className={TEXT}>
          {topicsNowGoTo(whatsNew, announcements)}{" "}
          <Address value={email} />.
        </p>
        <p className={TEXT}>
          Every e-mail has a link to unsubscribe. To change topics, open{" "}
          <PortalPath />
          {" "}in the portal.
        </p>
      </Card>
    );
  }

  const failure = failureOf(outcome);
  if (secret === null || failure === "unusable") {
    return (
      <Card title="This link can't be used anymore">
        <p className={TEXT}>
          Confirmation links work once and for {CONFIRMATION_HOURS} hours. If you already confirmed, you&apos;re all set.
        </p>
        <p className={TEXT}>
          Otherwise, request a new link in the portal under{" "}
          <PortalPath />.
        </p>
      </Card>
    );
  }

  return (
    <StepCard
      title="Confirm your e-mail updates"
      text="Confirm to get Autopilot Monitor updates at the address that received this link."
      button="Confirm subscription"
      working={working}
      failure={failure}
      onClick={run}
    >
      <p className={SMALL}>
        Didn&apos;t ask for this? Just close this page. Without confirmation nothing is sent, and the request is deleted
        after {CONFIRMATION_HOURS} hours.
      </p>
    </StepCard>
  );
}

export function UnsubscribeCard({ secret, working, outcome, run }: LinkAction<EmailUpdatesUnsubscribeResponse>) {
  if (secret === undefined) return null;

  if (outcome !== null && "done" in outcome) {
    return (
      <Card title="You're unsubscribed">
        <p className={TEXT}>
          No more update e-mails go to{" "}
          <Address value={outcome.done.email} />.
        </p>
        <p className={TEXT}>
          Changed your mind? Subscribe again in the portal under{" "}
          <PortalPath />.
        </p>
      </Card>
    );
  }

  const failure = failureOf(outcome);
  if (secret === null || failure === "unusable") {
    return (
      <Card title="This link is no longer active">
        <p className={TEXT}>The subscription it belonged to has already ended.</p>
        <p className={TEXT}>
          Still getting update e-mails? Use the unsubscribe link in the latest one, or open{" "}
          <PortalPath />
          {" "}in the portal.
        </p>
      </Card>
    );
  }

  return (
    <StepCard
      title="Unsubscribe from e-mail updates"
      text="You'll stop getting Autopilot Monitor updates at the address that received this e-mail."
      button="Unsubscribe"
      working={working}
      failure={failure}
      onClick={run}
    />
  );
}
