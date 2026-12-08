"use client";

import { sitePageUrl } from "@/lib/config";
import {
  CONFIRMATION_HOURS,
  MAX_ADDRESS_CHARS,
  formChanged,
  formProblem,
  statusOf,
  type EmailUpdatesForm,
} from "@/lib/emailUpdates";
import { formatCalendarDate } from "@/lib/formatting";
import type { EmailUpdatesStatusResponse } from "@/lib/generated/wire-types.generated";
import { MailIcon } from "./MailIcon";

const FIELD_CLASS =
  "w-full px-3 py-2 border border-gray-300 dark:border-gray-600 rounded-md text-sm bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 placeholder-gray-400 focus:outline-none focus:ring-2 focus:ring-green-500 focus:border-green-500 disabled:opacity-60";
const BUTTON_GRAY =
  "px-4 py-2 bg-gray-200 dark:bg-gray-600 text-gray-700 dark:text-gray-200 rounded-md hover:bg-gray-300 dark:hover:bg-gray-500 transition-colors disabled:opacity-50";
const BUTTON_GREEN =
  "px-4 py-2 bg-green-600 text-white rounded-md hover:bg-green-700 transition-colors disabled:opacity-50 flex items-center gap-2";
const LINK_GREEN = "font-medium text-green-700 dark:text-green-400 hover:underline disabled:opacity-50";
const CHECK_CIRCLE = "M9 12l2 2 4-4m6 2a9 9 0 11-18 0 9 9 0 0118 0z";

const TOPICS = [
  { key: "whatsNew", label: "What's new", hint: "New features and fixes in the portal and the agent." },
  {
    key: "announcements",
    label: "Service announcements",
    hint: "Incidents, maintenance and changes that may need action, including advance notice of changes to the data processing agreement.",
  },
] as const;

export type EmailUpdatesAction = "subscribe" | "save" | "resend" | "end";

/**
 * A failed action: what to show, and whether it was the confirmation-mail limit, after which no new link can be
 * asked for yet.
 */
export interface EmailUpdatesError {
  text: string;
  limit: boolean;
}

export interface EmailUpdatesDialogViewProps {
  /** Null while the first read runs. */
  status: EmailUpdatesStatusResponse | null;
  loadError: string | null;
  form: EmailUpdatesForm;
  /** View as: the status only, no control that writes. */
  readOnly: boolean;
  busy: EmailUpdatesAction | null;
  error: EmailUpdatesError | null;
  /** After Unsubscribe: the address that gets no more mails. */
  unsubscribedFrom: string | null;
  /** After "send it again": a new link is out, and the one before stopped working. */
  resent: boolean;
  onFormChange: (form: EmailUpdatesForm) => void;
  onAction: (action: EmailUpdatesAction) => void;
  onClose: () => void;
}

/** The card's content per state, as in the approved mock (S1); markup only, so tests render it without a browser. */
export function EmailUpdatesDialogView(props: EmailUpdatesDialogViewProps) {
  const { status, loadError, readOnly, onClose } = props;
  const state = status ? statusOf(status) : null;

  return (
    <div className="p-6">
      <div className="flex items-center mb-4">
        <div className="flex-shrink-0 w-12 h-12 bg-green-100 dark:bg-green-900/40 rounded-full flex items-center justify-center">
          <MailIcon className="w-6 h-6 text-green-600 dark:text-green-400" />
        </div>
        <h3 id="email-updates-title" className="ml-4 text-lg font-semibold text-gray-900 dark:text-gray-100">
          E-mail updates
        </h3>
      </div>

      {loadError ? (
        <>
          <ErrorBox text={loadError} />
          <div className="flex justify-end">
            <button type="button" onClick={onClose} className={BUTTON_GRAY}>
              Close
            </button>
          </div>
        </>
      ) : !status ? (
        <div className="flex justify-center py-10" role="status" aria-label="Loading">
          <div className="animate-spin rounded-full h-6 w-6 border-b-2 border-green-600" />
        </div>
      ) : state === "pending" ? (
        <PendingState {...props} status={status} />
      ) : state === "confirmed" ? (
        <ConfirmedState {...props} status={status} />
      ) : (
        <FormState {...props} />
      )}

      {readOnly && !loadError && (
        <p className="mt-4 text-xs text-gray-500 dark:text-gray-400">View as is read-only.</p>
      )}
    </div>
  );
}

function FormState({ form, readOnly, busy, error, unsubscribedFrom, onFormChange, onAction, onClose }: EmailUpdatesDialogViewProps) {
  const problem = formProblem(form);
  return (
    <>
      {unsubscribedFrom && (
        <GreenBox icon="check">
          <p>
            Unsubscribed. No more update e-mails go to{" "}
            <span className="font-medium">{unsubscribedFrom}</span>.
          </p>
        </GreenBox>
      )}
      <p className="text-sm text-gray-700 dark:text-gray-300 mb-4">
        Get What&apos;s new and Service announcements by e-mail. We send one message whenever new entries are published.
      </p>
      {error && <ErrorBox text={error.text} />}
      <Topics form={form} disabled={readOnly || busy !== null} onFormChange={onFormChange} />
      <Address
        form={form}
        disabled={readOnly || busy !== null}
        hint="We send a confirmation link to this address first."
        onFormChange={onFormChange}
      />
      <p className="text-xs text-gray-500 dark:text-gray-400 mb-6">
        Every e-mail has a link to unsubscribe. See the{" "}
        <a href={sitePageUrl("/privacy")} target="_blank" rel="noopener noreferrer" className={LINK_GREEN}>
          Privacy Policy
        </a>
        .
      </p>
      <div className="flex justify-end gap-3">
        {readOnly ? (
          <button type="button" onClick={onClose} className={BUTTON_GRAY}>
            Close
          </button>
        ) : (
          <>
            <button type="button" onClick={onClose} disabled={busy !== null} className={BUTTON_GRAY}>
              Cancel
            </button>
            <button
              type="button"
              onClick={() => onAction("subscribe")}
              disabled={busy !== null || problem !== null}
              title={problem ?? undefined}
              className={BUTTON_GREEN}
            >
              {busy === "subscribe" && <Spinner />}
              Subscribe
            </button>
          </>
        )}
      </div>
    </>
  );
}

function PendingState({ status, readOnly, busy, error, resent, onAction, onClose }: EmailUpdatesDialogViewProps & { status: EmailUpdatesStatusResponse }) {
  return (
    <>
      <GreenBox icon="mail">
        <p className="font-medium">Check your inbox</p>
        <p>
          We sent a confirmation link to{" "}
          <span className="font-medium">{status.email}</span>. Updates start once you confirm. The link works for{" "}
          {CONFIRMATION_HOURS} hours.
        </p>
      </GreenBox>
      {error && <ErrorBox text={error.text} />}
      {resent ? (
        <p className="text-sm text-gray-700 dark:text-gray-300 mb-6">We sent a new link. The one before no longer works.</p>
      ) : (
        // After the limit no new link can be asked for yet (its message names the wait); after any other failure
        // "send it again" stays, so the person can try once more.
        !readOnly &&
        !error?.limit && (
          <p className="text-sm text-gray-700 dark:text-gray-300 mb-6">
            Didn&apos;t get it? Check your junk folder, or{" "}
            <button type="button" onClick={() => onAction("resend")} disabled={busy !== null} className={`${LINK_GREEN} inline-flex items-center gap-1`}>
              send it again
              {busy === "resend" && <Spinner />}
            </button>
            .
          </p>
        )
      )}
      <div className={`flex items-center gap-3 ${readOnly ? "justify-end" : "justify-between"}`}>
        {!readOnly && (
          <button
            type="button"
            onClick={() => onAction("end")}
            disabled={busy !== null}
            className="inline-flex items-center gap-2 text-sm font-medium text-gray-500 dark:text-gray-400 hover:text-gray-700 dark:hover:text-gray-200 hover:underline disabled:opacity-50"
          >
            {busy === "end" && <Spinner />}
            Cancel request
          </button>
        )}
        <button type="button" onClick={onClose} disabled={busy !== null} className={BUTTON_GREEN}>
          Close
        </button>
      </div>
    </>
  );
}

function ConfirmedState({ status, form, readOnly, busy, error, onFormChange, onAction, onClose }: EmailUpdatesDialogViewProps & { status: EmailUpdatesStatusResponse }) {
  const problem = formProblem(form);
  const changed = formChanged(form, status);
  return (
    <>
      <GreenBox icon="check">
        <p>{status.confirmedUtc ? `Subscribed since ${formatCalendarDate(status.confirmedUtc)}.` : "Subscribed."}</p>
      </GreenBox>
      {error && <ErrorBox text={error.text} />}
      <Topics form={form} disabled={readOnly || busy !== null} onFormChange={onFormChange} />
      <Address
        form={form}
        disabled={readOnly || busy !== null}
        hint="A new address pauses updates until you confirm it."
        onFormChange={onFormChange}
      />
      <div className={`flex items-center gap-3 mt-6 ${readOnly ? "justify-end" : "justify-between"}`}>
        {!readOnly && (
          <button
            type="button"
            onClick={() => onAction("end")}
            disabled={busy !== null}
            className="inline-flex items-center gap-2 text-sm font-medium text-red-600 dark:text-red-400 hover:underline disabled:opacity-50"
          >
            {busy === "end" && <Spinner />}
            Unsubscribe
          </button>
        )}
        <div className="flex gap-3">
          <button type="button" onClick={onClose} disabled={busy !== null} className={BUTTON_GRAY}>
            Close
          </button>
          {!readOnly && (
            <button
              type="button"
              onClick={() => onAction("save")}
              disabled={busy !== null || !changed || problem !== null}
              title={changed ? problem ?? undefined : undefined}
              className={BUTTON_GREEN}
            >
              {busy === "save" && <Spinner />}
              Save
            </button>
          )}
        </div>
      </div>
    </>
  );
}

function Topics({ form, disabled, onFormChange }: { form: EmailUpdatesForm; disabled: boolean; onFormChange: (form: EmailUpdatesForm) => void }) {
  return (
    <fieldset className="mb-4">
      <legend className="block text-sm font-medium text-gray-700 dark:text-gray-300 mb-1">Topics</legend>
      {TOPICS.map(topic => (
        <label key={topic.key} className="flex items-start gap-3 py-1.5">
          <input
            type="checkbox"
            checked={form[topic.key]}
            disabled={disabled}
            onChange={e => onFormChange({ ...form, [topic.key]: e.target.checked })}
            className="mt-0.5 h-4 w-4 flex-shrink-0 rounded border-gray-300 accent-green-600"
          />
          <span>
            <span className="block text-sm font-medium text-gray-900 dark:text-gray-100">{topic.label}</span>
            <span className="block text-xs text-gray-500 dark:text-gray-400">{topic.hint}</span>
          </span>
        </label>
      ))}
    </fieldset>
  );
}

function Address({ form, disabled, hint, onFormChange }: { form: EmailUpdatesForm; disabled: boolean; hint: string; onFormChange: (form: EmailUpdatesForm) => void }) {
  return (
    <div className="mb-4">
      <label htmlFor="email-updates-address" className="block text-sm font-medium text-gray-700 dark:text-gray-300 mb-1">
        E-mail address
      </label>
      <input
        id="email-updates-address"
        type="email"
        value={form.email}
        onChange={e => onFormChange({ ...form, email: e.target.value })}
        maxLength={MAX_ADDRESS_CHARS}
        disabled={disabled}
        autoComplete="email"
        placeholder="your.email@company.com"
        className={FIELD_CLASS}
      />
      <p className="text-xs text-gray-500 dark:text-gray-400 mt-1">{hint}</p>
    </div>
  );
}

/** Green note: the envelope while a link is out, the check mark for a finished step. */
function GreenBox({ icon, children }: { icon: "mail" | "check"; children: React.ReactNode }) {
  const iconClass = "w-5 h-5 text-green-600 dark:text-green-400 flex-shrink-0 mt-0.5";
  return (
    <div className="mb-4 p-4 bg-green-50 dark:bg-green-900/20 border border-green-200 dark:border-green-800 rounded-lg flex items-start gap-3">
      {icon === "mail" ? (
        <MailIcon className={iconClass} />
      ) : (
        <svg className={iconClass} fill="none" viewBox="0 0 24 24" stroke="currentColor" strokeWidth={2} aria-hidden="true">
          <path strokeLinecap="round" strokeLinejoin="round" d={CHECK_CIRCLE} />
        </svg>
      )}
      <div className="text-sm text-green-800 dark:text-green-300 space-y-1">{children}</div>
    </div>
  );
}

function ErrorBox({ text }: { text: string }) {
  return (
    <div role="alert" className="mb-4 p-3 bg-red-50 dark:bg-red-900/20 border border-red-200 dark:border-red-800 rounded-lg text-sm text-red-700 dark:text-red-300">
      {text}
    </div>
  );
}

function Spinner() {
  return <div className="animate-spin rounded-full h-4 w-4 border-b-2 border-current" aria-hidden="true" />;
}
