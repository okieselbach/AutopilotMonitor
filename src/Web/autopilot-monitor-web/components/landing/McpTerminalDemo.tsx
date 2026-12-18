"use client";

import { useEffect, useRef, useState } from "react";
import { useInViewActive } from "@/hooks/useInViewActive";
import { useMediaQuery } from "@/hooks/useMediaQuery";

type Step =
  | { kind: "user"; text: string }
  | { kind: "tool"; text: string }
  | { kind: "out"; text: string; accent?: "success" | "warn" | "high" | "dim" }
  | { kind: "gap" };

/**
 * Scripted MCP session, based on a real production analysis (anonymized):
 * a failed first attempt whose ESP HRESULT decodes to an unmapped
 * installer exit code — the kind of root cause that costs a human an
 * afternoon. Tool names mirror the actual MCP server. The second half turns
 * the finding into a rule: test_rule's validation and both dry-run verdicts
 * are the real results of a dry-run against the same two sessions
 * (2026-10-11), anonymized like the rest.
 */
const SCRIPT: Step[] = [
  { kind: "user", text: "CONTOSO-3812 failed enrollment this morning — what happened?" },
  { kind: "tool", text: 'find_sessions({ by: "filters", deviceName: "CONTOSO-3812" })' },
  { kind: "tool", text: 'get_session({ view: "summary", sessionId: "e6a1…f43b" })' },
  { kind: "tool", text: 'get_session({ view: "summary", sessionId: "98db…16af" })' },
  { kind: "gap" },
  { kind: "out", text: "Two attempts on Jul 29 — first failed, the retry succeeded:" },
  { kind: "out", text: "  #1  11:05–11:17  ✗ esp_terminal_failure (0x8007EA61) · 7/8 apps", accent: "high" },
  { kind: "out", text: "  #2  12:05–12:20  ✓ Succeeded · 8/8 apps · same network, same package", accent: "success" },
  { kind: "gap" },
  { kind: "out", text: "Root cause — Contoso CRM App:" },
  { kind: "out", text: '  11:14:58  IME: "Admin did NOT set mapping for lpExitCode: 60001"', accent: "dim" },
  { kind: "out", text: "  ESP HRESULT 0x8007EA61 = Win32 error 0xEA61 = 60001 decimal — the ESP", accent: "warn" },
  { kind: "out", text: "  escalated the unmapped installer exit code to a terminal failure.", accent: "warn" },
  { kind: "out", text: "  60001 is PSADT's generic unhandled-exception code. It's transient:", accent: "dim" },
  { kind: "out", text: "  the same package installed cleanly in 75 s on the retry.", accent: "dim" },
  { kind: "gap" },
  { kind: "out", text: "Recommendation  Map exit code 60001 in the Win32 app — better, fix the", accent: "success" },
  { kind: "out", text: "                PSADT package to log and handle the underlying error.", accent: "success" },
  { kind: "gap" },
  { kind: "out", text: "Want me to write a rule so this gets flagged automatically next time?" },
  { kind: "gap" },
  { kind: "user", text: "Yes — and test it on both attempts." },
  { kind: "tool", text: 'test_rule({ mode: "validate", rule })' },
  { kind: "tool", text: 'test_rule({ mode: "session", sessionId: "e6a1…f43b", rule })' },
  { kind: "tool", text: 'test_rule({ mode: "session", sessionId: "98db…16af", rule })' },
  { kind: "gap" },
  { kind: "out", text: 'ANALYZE-CUSTOM-110 "Unmapped installer exit code stopped the ESP"' },
  { kind: "out", text: "  valid · 0 errors · 0 warnings", accent: "dim" },
  { kind: "out", text: "  #1  fired · confidence 85 · exit 60001 ↔ ESP 0x8007EA61", accent: "success" },
  { kind: "out", text: "  #2  required_condition_not_met · stays silent", accent: "dim" },
  { kind: "gap" },
  { kind: "out", text: "Paste the JSON under Rules → Analyze Rules → Create Custom Rule," },
  { kind: "out", text: "or submit it for the community pool." },
];

const TYPE_MS = 32;
const TOOL_MS = 950;
const OUT_MS = 240;
const RESTART_PAUSE_MS = 7000;
const START_THRESHOLD = 0.3;

export function McpTerminalDemo() {
  const ref = useRef<HTMLDivElement>(null);
  const reduced = useMediaQuery("(prefers-reduced-motion: reduce)");
  // The typing chain below is a setTimeout loop (every 32 ms while typing) that
  // would otherwise run forever once started. It starts when 30% of the terminal
  // is in view and then runs only while the terminal is on screen in a visible
  // tab: scrolled away or tab hidden = no timers; back = resume at the current step.
  const active = useInViewActive(ref, { startThreshold: START_THRESHOLD, disabled: reduced });
  const [stepIndex, setStepIndex] = useState(0);
  const [charCount, setCharCount] = useState(0);
  // Reduced motion shows the finished transcript immediately — derived, not seeded.
  const effectiveStepIndex = reduced ? SCRIPT.length : stepIndex;

  useEffect(() => {
    if (!active || reduced) return;

    if (stepIndex >= SCRIPT.length) {
      const timer = window.setTimeout(() => {
        setStepIndex(0);
        setCharCount(0);
      }, RESTART_PAUSE_MS);
      return () => window.clearTimeout(timer);
    }

    const step = SCRIPT[stepIndex];
    if (step.kind === "user" && charCount < step.text.length) {
      const timer = window.setTimeout(() => setCharCount(c => c + 1), TYPE_MS);
      return () => window.clearTimeout(timer);
    }

    const delay = step.kind === "tool" ? TOOL_MS : step.kind === "user" ? 500 : OUT_MS;
    const timer = window.setTimeout(() => {
      setStepIndex(i => i + 1);
      // Every user line types from its first character, not from where the previous one ended.
      setCharCount(0);
    }, delay);
    return () => window.clearTimeout(timer);
  }, [active, reduced, stepIndex, charCount]);

  // The transcript outgrows the fixed-height window: keep the newest line in view, like a terminal.
  // Reduced motion shows the whole transcript at once and leaves scrolling to the reader.
  const scrollRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    const el = scrollRef.current;
    if (el && !reduced) el.scrollTop = el.scrollHeight;
  }, [reduced, stepIndex, charCount]);

  const finished = effectiveStepIndex >= SCRIPT.length;

  const renderStep = (step: Step, index: number) => {
    if (index > effectiveStepIndex) return null;
    const isCurrent = index === effectiveStepIndex;

    switch (step.kind) {
      case "user": {
        const text = isCurrent ? step.text.slice(0, charCount) : step.text;
        return (
          <div key={index} className="flex gap-2">
            <span className="text-[var(--lp-accent)] shrink-0">❯</span>
            <span className={`text-[var(--lp-term-ink)] ${isCurrent && !reduced ? "lp-cursor" : ""}`}>{text}</span>
          </div>
        );
      }
      case "tool": {
        const pending = isCurrent && !reduced;
        return (
          <div key={index} className="lp-event-in flex items-center gap-2 pl-4">
            <span className={pending ? "text-[var(--lp-term-faint)]" : "text-[var(--lp-accent)]"}>
              {pending ? "◌" : "✓"}
            </span>
            <span className="text-[var(--lp-term-faint)]">{step.text}</span>
          </div>
        );
      }
      case "gap":
        return <div key={index} className="h-2" />;
      case "out": {
        const color =
          step.accent === "success"
            ? "text-[var(--lp-term-ok)]"
            : step.accent === "warn"
              ? "text-[var(--lp-term-warn)]"
              : step.accent === "high"
                ? "text-[var(--lp-term-high)]"
                : step.accent === "dim"
                  ? "text-[var(--lp-term-faint)]"
                  : "text-[var(--lp-term-ink)]";
        return (
          <div key={index} className={`lp-event-in whitespace-pre-wrap ${color}`}>
            {step.text}
          </div>
        );
      }
    }
  };

  return (
    <div
      ref={ref}
      className="rounded-2xl border border-[var(--lp-term-line)] bg-[var(--lp-term-bg)] shadow-2xl shadow-black/20 overflow-hidden text-left"
    >
      <div className="flex items-center gap-2 px-4 py-2.5 border-b border-[var(--lp-term-line)]">
        <span className="w-2.5 h-2.5 rounded-full bg-[#f16057]" />
        <span className="w-2.5 h-2.5 rounded-full bg-[#f5bd4f]" />
        <span className="w-2.5 h-2.5 rounded-full bg-[#57c454]" />
        <span className="ml-2 text-[11px] text-[var(--lp-term-faint)] font-mono truncate">
          AI assistant — connected to Autopilot Monitor MCP
        </span>
      </div>
      <div
        ref={scrollRef}
        className={`px-4 sm:px-5 py-4 font-mono text-[11px] sm:text-[12.5px] leading-[1.7] h-[430px] sm:h-[460px] overflow-x-auto ${reduced ? "overflow-y-auto" : "overflow-y-hidden"}`}
      >
        {SCRIPT.map(renderStep)}
        {finished && !reduced && (
          <div className="mt-2 flex gap-2">
            <span className="text-[var(--lp-accent)]">❯</span>
            <span className="lp-cursor" />
          </div>
        )}
      </div>
    </div>
  );
}
