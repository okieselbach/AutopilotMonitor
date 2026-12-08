"use client";

import { createDialogStore } from "@/lib/dialogStore";

/**
 * Open state of the "Send feedback" dialog. A module store, like whatsNewStore, because
 * unrelated triggers open the one dialog the root layout mounts: the help menu (desktop and
 * mobile), the dashboard banner and the Submit Logs page for roles that cannot submit files.
 */
const store = createDialogStore("feedback_dialog_opened");

export const useFeedbackDialogState = store.useState;
export const openFeedbackDialog = store.open;
export const closeFeedbackDialog = store.close;
