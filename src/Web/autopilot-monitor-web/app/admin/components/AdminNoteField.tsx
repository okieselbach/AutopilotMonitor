"use client";

import { useState } from "react";
import { apiErrorText } from "@/lib/apiClient";

interface AdminNoteFieldProps {
  /** The note as saved. A new value from the parent replaces the draft unless it is what was just saved. */
  note: string;
  /** False for a Global Reader: the field is read-only and Save stays disabled. */
  canMutate: boolean;
  /** Saves the draft; rejects with the API error, which the field shows next to Save. */
  onSave: (note: string) => Promise<void>;
  placeholder: string;
  rows?: number;
  maxLength?: number;
  /** When set, a Cancel button sits next to Save. */
  onCancel?: () => void;
  autoFocus?: boolean;
}

/**
 * The operator's internal note editor shared by the admin queues (session reports, user feedback):
 * a textarea with Save, a "Saved" tick and the error of a failed save.
 */
export function AdminNoteField({
  note,
  canMutate,
  onSave,
  placeholder,
  rows = 3,
  maxLength,
  onCancel,
  autoFocus,
}: AdminNoteFieldProps) {
  const [draft, setDraft] = useState(note);
  const [saving, setSaving] = useState(false);
  const [result, setResult] = useState<"saved" | string | null>(null);

  // Adjust-during-render (react.dev "storing information from previous renders"): a note the parent
  // swaps in replaces the draft, except the one this field just saved, so its "Saved" tick stays.
  const [prevNote, setPrevNote] = useState(note);
  if (prevNote !== note) {
    setPrevNote(note);
    if (note !== draft) {
      setDraft(note);
      setResult(null);
    }
  }

  const save = async () => {
    try {
      setSaving(true);
      setResult(null);
      await onSave(draft);
      setResult("saved");
    } catch (err) {
      setResult(apiErrorText(err, "Failed to save note"));
    } finally {
      setSaving(false);
    }
  };

  return (
    <>
      <textarea
        value={draft}
        onChange={e => { setDraft(e.target.value); setResult(null); }}
        readOnly={!canMutate}
        rows={rows}
        maxLength={maxLength}
        autoFocus={autoFocus}
        placeholder={canMutate ? placeholder : "No note"}
        className="w-full text-sm rounded-md border border-gray-300 dark:border-gray-600 bg-white dark:bg-gray-700 text-gray-900 dark:text-gray-100 px-3 py-2 focus:outline-none focus:ring-2 focus:ring-green-500 resize-none placeholder:text-gray-400 read-only:opacity-60 read-only:cursor-not-allowed"
      />
      <div className="flex items-center justify-between gap-2 mt-1.5">
        <div className="text-xs min-w-0">
          {result === "saved" && (
            <span className="text-green-600 dark:text-green-400 flex items-center gap-1">
              <svg className="w-3.5 h-3.5" fill="none" stroke="currentColor" viewBox="0 0 24 24">
                <path strokeLinecap="round" strokeLinejoin="round" strokeWidth={2} d="M5 13l4 4L19 7" />
              </svg>
              Saved
            </span>
          )}
          {result && result !== "saved" && (
            <span className="text-red-600 dark:text-red-400">{result}</span>
          )}
        </div>
        <div className="flex items-center gap-2 flex-shrink-0">
          {onCancel && (
            <button
              type="button"
              onClick={onCancel}
              disabled={saving}
              className="px-3 py-1.5 text-xs font-medium text-gray-600 hover:text-gray-900 dark:text-gray-300 dark:hover:text-gray-100 rounded-md transition-colors disabled:opacity-50"
            >
              Cancel
            </button>
          )}
          <button
            type="button"
            onClick={save}
            disabled={!canMutate || saving}
            className="flex items-center gap-1.5 px-3 py-1.5 bg-green-600 hover:bg-green-700 disabled:bg-indigo-400 text-white rounded-md transition-colors text-xs font-medium disabled:cursor-not-allowed"
          >
            {saving ? (
              <>
                <svg className="animate-spin h-3 w-3" fill="none" viewBox="0 0 24 24">
                  <circle className="opacity-25" cx="12" cy="12" r="10" stroke="currentColor" strokeWidth="4" />
                  <path className="opacity-75" fill="currentColor" d="M4 12a8 8 0 018-8V0C5.373 0 0 5.373 0 12h4z" />
                </svg>
                Saving...
              </>
            ) : "Save Note"}
          </button>
        </div>
      </div>
    </>
  );
}
