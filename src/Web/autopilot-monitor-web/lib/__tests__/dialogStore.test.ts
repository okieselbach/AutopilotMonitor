import { describe, expect, it, vi } from "vitest";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";

vi.mock("@/lib/appInsights", () => ({ trackEvent: vi.fn() }));

import { trackEvent } from "@/lib/appInsights";
import { openEmailUpdatesDialog, useEmailUpdatesDialogState } from "../emailUpdatesDialogStore";
import { openFeedbackDialog } from "../feedbackDialogStore";

describe("createDialogStore", () => {
  it("records each dialog's own event with the trigger that opened it", () => {
    openEmailUpdatesDialog("help");
    expect(trackEvent).toHaveBeenLastCalledWith("email_updates_opened", { source: "help" });
    openFeedbackDialog("overflow");
    expect(trackEvent).toHaveBeenLastCalledWith("feedback_dialog_opened", { source: "overflow" });
  });

  it("is closed in the static HTML, also when a trigger already ran", () => {
    openEmailUpdatesDialog("whats_new");
    function Probe() {
      const { open, source } = useEmailUpdatesDialogState();
      return createElement("span", null, `${open}:${source}`);
    }
    expect(renderToStaticMarkup(createElement(Probe))).toBe("<span>false:</span>");
  });
});
