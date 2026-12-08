"use client";

import { createDialogStore } from "@/lib/dialogStore";

/**
 * Open state of the "E-mail updates" dialog. Unrelated triggers open the one dialog the root layout mounts: the
 * help menu (desktop and narrow screens), the footer of the What's new panel and the "Manage subscription" link
 * of every update mail (`?email-updates=1`).
 */
const store = createDialogStore("email_updates_opened");

export const useEmailUpdatesDialogState = store.useState;
export const openEmailUpdatesDialog = store.open;
export const closeEmailUpdatesDialog = store.close;
