"use client";

import { useEffect, useState } from "react";
import { useAuth } from "@/contexts/AuthContext";
import { apiErrorText } from "@/lib/apiClient";
import { trackEvent } from "@/lib/appInsights";
import { confirmationLimitText, initialForm, statusOf, subscribeRequest, topicsLabel, type EmailUpdatesForm } from "@/lib/emailUpdates";
import { endEmailUpdates, getEmailUpdates, putEmailUpdates } from "@/lib/emailUpdatesApi";
import { closeEmailUpdatesDialog } from "@/lib/emailUpdatesDialogStore";
import type { EmailUpdatesStatusResponse } from "@/lib/generated/wire-types.generated";
import { EmailUpdatesDialogView, type EmailUpdatesAction, type EmailUpdatesError } from "./EmailUpdatesDialogView";
import { ModalPortal } from "./ModalPortal";

/**
 * The caller's own subscription to What's new and Service announcements by e-mail (plan
 * email-updates-subscription), opened from the help menu, the What's new panel and the update mails' "Manage
 * subscription" link. One read per opening (the host unmounts it while closed); every answer of the API is the
 * status after the change, so the dialog always shows what the backend holds. Under view as it shows the viewing
 * Global Admin's own status and changes nothing: the backend refuses every write there (D-437).
 */
export function EmailUpdatesDialog() {
  const { user, getAccessToken } = useAuth();
  const readOnly = !!user?.viewAs;
  const [upn] = useState(() => user?.upn ?? null);
  const [status, setStatus] = useState<EmailUpdatesStatusResponse | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);
  const [form, setForm] = useState<EmailUpdatesForm>(() => initialForm(null, upn));
  const [busy, setBusy] = useState<EmailUpdatesAction | null>(null);
  const [error, setError] = useState<EmailUpdatesError | null>(null);
  const [unsubscribedFrom, setUnsubscribedFrom] = useState<string | null>(null);
  const [resent, setResent] = useState(false);

  useEffect(() => {
    let cancelled = false;
    const load = async () => {
      try {
        const current = await getEmailUpdates(getAccessToken);
        if (cancelled) return;
        setStatus(current);
        setForm(initialForm(current, upn));
      } catch (err: unknown) {
        if (!cancelled) setLoadError(apiErrorText(err, "Your e-mail updates could not be loaded."));
      }
    };
    void load();
    return () => {
      cancelled = true;
    };
  }, [getAccessToken, upn]);

  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === "Escape" && !busy) closeEmailUpdatesDialog();
    };
    document.addEventListener("keydown", onKeyDown);
    return () => document.removeEventListener("keydown", onKeyDown);
  }, [busy]);

  const act = async (action: EmailUpdatesAction) => {
    if (busy || readOnly || !status) return;
    setBusy(action);
    setError(null);
    try {
      if (action === "end") {
        const before = status;
        setStatus(await endEmailUpdates(getAccessToken));
        trackEvent("email_updates_ended", { from: statusOf(before) });
        setUnsubscribedFrom(statusOf(before) === "confirmed" ? before.email ?? null : null);
        setForm(initialForm(before, upn));
        setResent(false);
        return;
      }

      // "send it again" repeats the pending request as stored; Subscribe and Save send the form.
      const request = action === "resend" ? subscribeRequest(initialForm(status, null), true) : subscribeRequest(form, action === "subscribe");
      const next = await putEmailUpdates(request, getAccessToken);
      if (action === "save" && statusOf(next) === "confirmed") {
        trackEvent("email_updates_saved", { topics: topicsLabel(next), addressChanged: false });
        closeEmailUpdatesDialog();
        return;
      }
      if (action === "save") trackEvent("email_updates_saved", { topics: topicsLabel(next), addressChanged: true });
      else if (action === "subscribe") trackEvent("email_updates_subscribed", { topics: topicsLabel(next) });
      else trackEvent("email_updates_resent");
      setStatus(next);
      setForm(initialForm(next, upn));
      setUnsubscribedFrom(null);
      setResent(action === "resend");
    } catch (err: unknown) {
      const limit = confirmationLimitText(err);
      setError(limit !== null ? { text: limit, limit: true } : { text: apiErrorText(err, "That did not work. Try again."), limit: false });
    } finally {
      setBusy(null);
    }
  };

  return (
    <ModalPortal>
      <div
        className="fixed inset-0 bg-black bg-opacity-50 flex items-center justify-center z-50 p-4"
        onClick={() => {
          if (!busy) closeEmailUpdatesDialog();
        }}
      >
        <div
          role="dialog"
          aria-modal="true"
          aria-labelledby="email-updates-title"
          className="bg-white dark:bg-gray-800 rounded-lg shadow-xl max-w-lg w-full max-h-[90vh] overflow-y-auto"
          onClick={e => e.stopPropagation()}
        >
          <EmailUpdatesDialogView
            status={status}
            loadError={loadError}
            form={form}
            readOnly={readOnly}
            busy={busy}
            error={error}
            unsubscribedFrom={unsubscribedFrom}
            resent={resent}
            onFormChange={setForm}
            onAction={action => void act(action)}
            onClose={closeEmailUpdatesDialog}
          />
        </div>
      </div>
    </ModalPortal>
  );
}
