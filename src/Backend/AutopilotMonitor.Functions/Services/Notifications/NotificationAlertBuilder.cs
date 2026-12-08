using AutopilotMonitor.Functions.Helpers;
using AutopilotMonitor.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using AutopilotMonitor.Shared.Models;
using AutopilotMonitor.Shared.Models.Notifications;
using AutopilotMonitor.Shared.Models.WhatsNew;

namespace AutopilotMonitor.Functions.Services.Notifications
{
    /// <summary>
    /// Builds channel-agnostic NotificationAlert instances for enrollment events.
    /// </summary>
    public static class NotificationAlertBuilder
    {
        public const string EnrollmentStartedEventType = "enrollment_started";
        public const string PreProvisioningResumedEventType = "preprovisioning_resumed";

        /// <summary>
        /// Whether the alert announces that a run has just begun (<see cref="BuildEnrollmentStartedAlert"/>):
        /// it is worth something only while the run is still going.
        /// </summary>
        public static bool IsStartAlert(string? eventType)
            => string.Equals(eventType, EnrollmentStartedEventType, StringComparison.Ordinal)
               || string.Equals(eventType, PreProvisioningResumedEventType, StringComparison.Ordinal);

        public static NotificationAlert BuildEnrollmentAlert(
            string? deviceName,
            string? serialNumber,
            string? manufacturer,
            string? model,
            bool success,
            string? failureReason,
            TimeSpan? duration,
            string? sessionUrl = null)
        {
            var title = success ? "\ud83d\udfe2 Enrollment Succeeded" : "\ud83d\udd34 Enrollment Failed";
            var themeColor = success ? "00B050" : "FF0000";
            var severity = success ? NotificationSeverity.Success : NotificationSeverity.Error;
            var summary = success
                ? $"Enrollment Succeeded: {deviceName ?? "Unknown Device"}"
                : $"Enrollment Failed: {deviceName ?? "Unknown Device"}";

            var durationText = duration.HasValue
                ? $"{(int)duration.Value.TotalMinutes}m {duration.Value.Seconds}s"
                : "\u2013";

            var hardwareText = BuildHardwareText(manufacturer, model);

            var facts = new List<NotificationFact>
            {
                new() { Name = "Device", Value = deviceName ?? "\u2013" },
                new() { Name = "Serial", Value = serialNumber ?? "\u2013" },
                new() { Name = "Hardware", Value = hardwareText },
                new() { Name = "Duration", Value = durationText },
            };

            if (!success && !string.IsNullOrEmpty(failureReason))
                facts.Add(new NotificationFact { Name = "Failure Reason", Value = failureReason });

            var alert = new NotificationAlert
            {
                EventType = success ? "enrollment_succeeded" : "enrollment_failed",
                Title = title,
                Summary = summary,
                Severity = severity,
                ThemeColor = themeColor,
                Facts = facts,
            };

            if (!string.IsNullOrEmpty(sessionUrl))
                alert.Actions.Add(new NotificationAction { Type = "openUrl", Title = "Open session", Url = sessionUrl });

            return alert;
        }

        /// <summary>
        /// Builds an "enrollment started" notification fired at session registration time.
        /// <paramref name="isResume"/> distinguishes a fresh Autopilot run from the WhiteGlove
        /// Part 2 resume (user-driven phase after a pre-provisioned device is delivered).
        /// </summary>
        public static NotificationAlert BuildEnrollmentStartedAlert(
            string? deviceName,
            string? serialNumber,
            string? manufacturer,
            string? model,
            bool isResume,
            string? sessionUrl = null)
        {
            var title = isResume
                ? "🟡 Pre-Provisioning Resumed"
                : "🟡 Enrollment Started";
            var summary = isResume
                ? $"Pre-Provisioning Resumed: {deviceName ?? "Unknown Device"}"
                : $"Enrollment Started: {deviceName ?? "Unknown Device"}";

            var hardwareText = BuildHardwareText(manufacturer, model);

            var alert = new NotificationAlert
            {
                EventType = isResume ? PreProvisioningResumedEventType : EnrollmentStartedEventType,
                Title = title,
                Summary = summary,
                Severity = NotificationSeverity.Info,
                ThemeColor = "0078D4",
                Facts = new List<NotificationFact>
                {
                    new() { Name = "Device", Value = deviceName ?? "–" },
                    new() { Name = "Serial", Value = serialNumber ?? "–" },
                    new() { Name = "Hardware", Value = hardwareText },
                    new() { Name = "Started At", Value = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'") },
                },
            };

            if (!string.IsNullOrEmpty(sessionUrl))
                alert.Actions.Add(new NotificationAction { Type = "openUrl", Title = "Open session", Url = sessionUrl });

            return alert;
        }

        public static NotificationAlert BuildWhiteGloveAlert(
            string? deviceName,
            string? serialNumber,
            string? manufacturer,
            string? model,
            bool success,
            TimeSpan? duration,
            string? sessionUrl = null)
        {
            var title = success ? "\ud83d\udfe2 Pre-Provisioning Completed" : "\ud83d\udd34 Pre-Provisioning Failed";
            var themeColor = success ? "0078D4" : "FF0000";
            var severity = success ? NotificationSeverity.Success : NotificationSeverity.Error;
            var summary = success
                ? $"Pre-Provisioning Completed: {deviceName ?? "Unknown Device"}"
                : $"Pre-Provisioning Failed: {deviceName ?? "Unknown Device"}";

            var durationText = duration.HasValue
                ? $"{(int)duration.Value.TotalMinutes}m {duration.Value.Seconds}s"
                : "\u2013";

            var hardwareText = BuildHardwareText(manufacturer, model);

            var alert = new NotificationAlert
            {
                EventType = success ? "preprovisioning_completed" : "preprovisioning_failed",
                Title = title,
                Summary = summary,
                Severity = severity,
                ThemeColor = themeColor,
                Facts = new List<NotificationFact>
                {
                    new() { Name = "Device", Value = deviceName ?? "\u2013" },
                    new() { Name = "Serial", Value = serialNumber ?? "\u2013" },
                    new() { Name = "Hardware", Value = hardwareText },
                    new() { Name = "Duration", Value = durationText },
                },
            };

            if (!string.IsNullOrEmpty(sessionUrl))
                alert.Actions.Add(new NotificationAction { Type = "openUrl", Title = "Open session", Url = sessionUrl });

            return alert;
        }

        public static NotificationAlert BuildTestAlert()
        {
            return new NotificationAlert
            {
                EventType = "test",
                Title = "\ud83d\udd14 Test Notification",
                Summary = "This is a test notification from Autopilot Monitor.",
                Severity = NotificationSeverity.Info,
                ThemeColor = "0078D4",
                Facts = new List<NotificationFact>
                {
                    new() { Name = "Device", Value = "TEST-DEVICE-001" },
                    new() { Name = "Serial", Value = "SN-TEST-12345" },
                    new() { Name = "Hardware", Value = "Test Manufacturer TestModel" },
                    new() { Name = "Duration", Value = "5m 30s" },
                },
                Actions = new List<NotificationAction>
                {
                    new() { Type = "openUrl", Title = "Open Autopilot Monitor", Url = Constants.PortalBaseUrl },
                },
            };
        }

        public static NotificationAlert BuildHardwareRejectedAlert(
            string? manufacturer, string? model, string? serialNumber)
        {
            var hardwareText = BuildHardwareText(manufacturer, model);

            return new NotificationAlert
            {
                EventType = "hardware_rejected",
                Title = "\ud83d\udfe1 Hardware Not Whitelisted",
                Summary = $"Device rejected: {hardwareText} is not in your hardware whitelist",
                Severity = NotificationSeverity.Warning,
                ThemeColor = "FFA500",
                Facts = new List<NotificationFact>
                {
                    new() { Name = "Manufacturer", Value = manufacturer ?? "\u2013" },
                    new() { Name = "Model", Value = model ?? "\u2013" },
                    new() { Name = "Serial", Value = serialNumber ?? "\u2013" },
                    new() { Name = "Data Quality", Value = "Unverified (pre-auth distress signal)" },
                },
                // No session exists for a rejected device: the whitelist page lists the rejected models.
                Actions = new List<NotificationAction>
                {
                    new() { Type = "openUrl", Title = "Open hardware whitelist", Url = Constants.PortalBaseUrl + Constants.PortalHardwareWhitelistPath },
                },
            };
        }

        /// <summary>
        /// Builds a notification alert for a single analyze-rule finding (rule-level notify:
        /// the tenant opted this rule into alerting specific notification channels). Fired only
        /// for NEWLY detected findings on the automatic enrollment-end path.
        /// </summary>
        public static NotificationAlert BuildRuleFiredAlert(
            RuleResult result,
            string? deviceName,
            string? serialNumber,
            string? sessionUrl = null)
        {
            var (emoji, themeColor, severity) = result.Severity switch
            {
                "critical" => ("🔴", "FF0000", NotificationSeverity.Error),
                "high" => ("🟠", "FF0000", NotificationSeverity.Error),
                "warning" => ("🟡", "FFA500", NotificationSeverity.Warning),
                _ => ("🔵", "0078D4", NotificationSeverity.Info),
            };

            var alert = new NotificationAlert
            {
                EventType = "analyze_rule_fired",
                Title = $"{emoji} Rule Fired: {result.RuleTitle}",
                Summary = $"Analyze rule {result.RuleId} fired on {deviceName ?? "Unknown Device"}",
                Severity = severity,
                ThemeColor = themeColor,
                Facts = new List<NotificationFact>
                {
                    new() { Name = "Device", Value = deviceName ?? "–" },
                    new() { Name = "Serial", Value = serialNumber ?? "–" },
                    new() { Name = "Rule", Value = $"{result.RuleId} – {result.RuleTitle}" },
                    new() { Name = "Severity", Value = result.Severity ?? "–" },
                    new() { Name = "Category", Value = result.Category ?? "–" },
                    new() { Name = "Confidence", Value = $"{result.ConfidenceScore}%" },
                },
            };

            var explanation = RenderExplanation(result, RuleFiredExplanationMaxLength);
            if (explanation.Length > 0)
                alert.Sections.Add(new NotificationSection { Title = "Explanation", Text = explanation });

            if (!string.IsNullOrEmpty(sessionUrl))
                alert.Actions.Add(new NotificationAction { Type = "openUrl", Title = "Open session", Url = sessionUrl });

            return alert;
        }

        /// <summary>
        /// Appends rule results as notification sections (warning/high/critical only, max 5).
        /// </summary>
        public static void AddRuleResultSections(NotificationAlert alert, List<RuleResult> ruleResults)
        {
            if (ruleResults == null || ruleResults.Count == 0)
                return;

            var significant = ruleResults
                .Where(r => r.Severity is "warning" or "high" or "critical")
                .OrderByDescending(r => r.Severity == "critical" ? 3 : r.Severity == "high" ? 2 : 1)
                .Take(5)
                .ToList();

            if (significant.Count == 0)
                return;

            foreach (var r in significant)
            {
                var emoji = r.Severity switch
                {
                    "critical" => "\ud83d\udd34",
                    "high" => "\ud83d\udfe0",
                    _ => "\ud83d\udfe1"
                };

                alert.Sections.Add(new NotificationSection
                {
                    Title = $"{emoji} {r.RuleTitle}",
                    Text = RenderExplanation(r, RuleSectionExplanationMaxLength)
                });
            }
        }

        internal const int RuleFiredExplanationMaxLength = 300;
        internal const int RuleSectionExplanationMaxLength = 200;

        /// <summary>
        /// A stored <see cref="RuleResult.Explanation"/> is the rule's template. Tokens are
        /// resolved BEFORE the cut: cutting first would split a placeholder or spend the
        /// budget on placeholder names instead of the values.
        /// </summary>
        private static string RenderExplanation(RuleResult result, int maxLength)
            => TruncateAtBoundary(
                RuleTemplateInterpolator.InterpolateForNotification(result.Explanation, result.MatchedConditions),
                maxLength);

        /// <summary>
        /// Shortens to at most <paramref name="maxLength"/> characters at the last line break
        /// inside the limit, else the last sentence end, else the last word. A boundary in the
        /// first half of the limit is not taken, so the cut never throws away most of the budget.
        /// A bold or code span the cut left open is closed by dropping its opening marker.
        /// </summary>
        internal static string TruncateAtBoundary(string text, int maxLength)
        {
            const string marker = " …";
            if (text.Length <= maxLength)
                return text;

            var window = text[..(maxLength - marker.Length)];
            var floor = window.Length / 2;

            var cut = window.LastIndexOf('\n');
            if (cut < floor)
            {
                cut = -1;
                for (var i = window.Length - 2; i >= floor; i--)
                {
                    if (window[i] is '.' or '!' or '?' && char.IsWhiteSpace(window[i + 1]))
                    {
                        cut = i + 1;
                        break;
                    }
                }
            }
            if (cut < floor)
                cut = window.LastIndexOf(' ');
            if (cut < floor)
                cut = window.Length;

            var kept = DropUnpairedMarker(DropUnpairedMarker(window[..cut], "**"), "`");
            return kept.TrimEnd() + marker;
        }

        private static string DropUnpairedMarker(string text, string markdownMarker)
        {
            var count = 0;
            var last = -1;
            for (var i = text.IndexOf(markdownMarker, StringComparison.Ordinal); i >= 0;
                 i = text.IndexOf(markdownMarker, i + markdownMarker.Length, StringComparison.Ordinal))
            {
                count++;
                last = i;
            }
            return count % 2 == 0 ? text : text.Remove(last, markdownMarker.Length);
        }

        /// <summary>
        /// Builds a notification alert for an SLA breach. Dispatches on
        /// <paramref name="breachType"/>: <c>SuccessRate</c>, <c>Duration</c>, or <c>AppInstall</c>.
        /// Unknown types fall back to a neutral template rather than silently rendering as Duration.
        /// </summary>
        public static NotificationAlert BuildSlaBreachAlert(
            string tenantId, string tenantName, double currentRate, double targetRate,
            int totalSessions, int failedSessions, string breachType, string? dashboardUrl = null,
            string? extraContext = null)
        {
            var themeColor = "FFA500"; // warning orange
            string title;
            string summary;
            string period;
            string label;
            var facts = TenantFacts(tenantId, tenantName);

            switch (breachType)
            {
                case "SuccessRate":
                    label = "Success Rate";
                    title = $"\ud83d\udfe1 SLA Breach: Success Rate {currentRate:F1}%";
                    summary = $"SLA breach: success rate {currentRate:F1}% is below target {targetRate:F1}%";
                    period = $"Last {SlaEvaluationWindow.WindowDays} days";
                    facts.Add(new NotificationFact { Name = "Breach Type", Value = label });
                    facts.Add(new NotificationFact { Name = "Current Rate", Value = $"{currentRate:F1}%" });
                    facts.Add(new NotificationFact { Name = "Target Rate", Value = $"{targetRate:F1}%" });
                    facts.Add(new NotificationFact { Name = "Total Sessions", Value = totalSessions.ToString() });
                    facts.Add(new NotificationFact { Name = "Failed Sessions", Value = failedSessions.ToString() });
                    break;

                case "Duration":
                    label = "Duration (P95)";
                    title = "\ud83d\udfe1 SLA Breach: P95 Duration Exceeds Target";
                    summary = $"SLA breach: P95 duration {currentRate:F1}min exceeds target {targetRate:F0}min";
                    period = $"Last {SlaEvaluationWindow.WindowDays} days";
                    facts.Add(new NotificationFact { Name = "Breach Type", Value = label });
                    facts.Add(new NotificationFact { Name = "Current P95", Value = $"{currentRate:F1} min" });
                    facts.Add(new NotificationFact { Name = "Target Max", Value = $"{targetRate:F0} min" });
                    break;

                case "AppInstall":
                    label = "App Install Success";
                    title = $"\ud83d\udfe1 SLA Breach: App Install Success Rate {currentRate:F1}%";
                    summary = $"SLA breach: app install success rate {currentRate:F1}% is below target {targetRate:F1}%";
                    period = "Current Week";
                    facts.Add(new NotificationFact { Name = "Breach Type", Value = label });
                    facts.Add(new NotificationFact { Name = "Current Rate", Value = $"{currentRate:F1}%" });
                    facts.Add(new NotificationFact { Name = "Target Rate", Value = $"{targetRate:F1}%" });
                    if (!string.IsNullOrEmpty(extraContext))
                        facts.Add(new NotificationFact { Name = "Top Failing App", Value = extraContext });
                    break;

                default:
                    label = breachType;
                    title = $"\ud83d\udfe1 SLA Breach: {breachType}";
                    summary = $"SLA breach: {breachType} current {currentRate:F1} vs target {targetRate:F1}";
                    period = "Current Period";
                    facts.Add(new NotificationFact { Name = "Breach Type", Value = label });
                    facts.Add(new NotificationFact { Name = "Current", Value = $"{currentRate:F1}" });
                    facts.Add(new NotificationFact { Name = "Target", Value = $"{targetRate:F1}" });
                    break;
            }

            facts.Add(new NotificationFact { Name = "Period", Value = period });

            var alert = new NotificationAlert
            {
                EventType = "sla_breach",
                Title = title,
                Summary = summary,
                Severity = NotificationSeverity.Warning,
                ThemeColor = themeColor,
                Facts = facts,
            };

            if (!string.IsNullOrEmpty(dashboardUrl))
                alert.Actions.Add(new NotificationAction { Type = "openUrl", Title = "Open SLA Dashboard", Url = dashboardUrl });

            return alert;
        }

        /// <summary>
        /// Builds a notification alert announcing an SLA breach has been resolved.
        /// Emitted once when a previously-active breach is no longer detected on the next evaluation.
        /// </summary>
        public static NotificationAlert BuildSlaResolvedAlert(
            string tenantId, string tenantName, string breachType, double? currentValue, double? targetValue,
            DateTime? firstBreachAt, DateTime resolvedAt, string? dashboardUrl = null)
        {
            var label = breachType switch
            {
                "SuccessRate" => "Success Rate",
                "Duration" => "Duration (P95)",
                "AppInstall" => "App Install Success",
                "ConsecutiveFailures" => "Consecutive Failures",
                _ => breachType
            };

            var durationText = firstBreachAt.HasValue
                ? FormatDuration(resolvedAt - firstBreachAt.Value)
                : "–";

            var facts = TenantFacts(tenantId, tenantName);
            facts.Add(new NotificationFact { Name = "Breach Type", Value = label });
            facts.Add(new NotificationFact { Name = "Active For", Value = durationText });

            if (currentValue.HasValue)
                facts.Add(new NotificationFact { Name = "Current", Value = $"{currentValue.Value:F1}" });
            if (targetValue.HasValue)
                facts.Add(new NotificationFact { Name = "Target", Value = $"{targetValue.Value:F1}" });

            var alert = new NotificationAlert
            {
                EventType = "sla_resolved",
                Title = $"🟢 SLA Breach Resolved: {label}",
                Summary = $"SLA breach resolved for {tenantName}: {label} is back within target.",
                Severity = NotificationSeverity.Success,
                ThemeColor = "00B050",
                Facts = facts,
            };

            if (!string.IsNullOrEmpty(dashboardUrl))
                alert.Actions.Add(new NotificationAction { Type = "openUrl", Title = "Open SLA Dashboard", Url = dashboardUrl });

            return alert;
        }

        private static string FormatDuration(TimeSpan span)
        {
            if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d {span.Hours}h";
            if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
            return $"{(int)span.TotalMinutes}m";
        }

        /// <summary>
        /// Builds a notification alert for consecutive enrollment failures.
        /// </summary>
        public static NotificationAlert BuildConsecutiveFailuresAlert(
            string tenantId, string tenantName, int consecutiveFailures,
            string? lastDeviceName, string? lastFailureReason, string? dashboardUrl = null)
        {
            var facts = TenantFacts(tenantId, tenantName);
            facts.Add(new NotificationFact { Name = "Consecutive Failures", Value = consecutiveFailures.ToString() });
            facts.Add(new NotificationFact { Name = "Last Device", Value = lastDeviceName ?? "\u2013" });
            facts.Add(new NotificationFact { Name = "Last Failure", Value = lastFailureReason ?? "\u2013" });

            var alert = new NotificationAlert
            {
                EventType = "consecutive_failures",
                Title = $"\ud83d\udd34 {consecutiveFailures} Consecutive Enrollment Failures",
                Summary = $"Alert: {consecutiveFailures} enrollments failed in a row for {tenantName}",
                Severity = NotificationSeverity.Error,
                ThemeColor = "FF0000",
                Facts = facts,
            };

            if (!string.IsNullOrEmpty(dashboardUrl))
                alert.Actions.Add(new NotificationAction { Type = "openUrl", Title = "Open SLA Dashboard", Url = dashboardUrl });

            return alert;
        }

        /// <summary>
        /// How an SLA alert names its tenant: "Tenant" carries the display name people read,
        /// "Tenant ID" the id an integration keys on. The push projection allow-lists only the first.
        /// </summary>
        private static List<NotificationFact> TenantFacts(string tenantId, string tenantName) => new()
        {
            new() { Name = "Tenant", Value = tenantName },
            new() { Name = "Tenant ID", Value = tenantId },
        };

        private static string BuildHardwareText(string? manufacturer, string? model)
        {
            var parts = new[]
            {
                string.IsNullOrEmpty(manufacturer) ? null : manufacturer.Trim(),
                string.IsNullOrEmpty(model) ? null : model.Trim()
            };

            var result = string.Join(" ", Array.FindAll(parts, p => p != null));
            return string.IsNullOrEmpty(result) ? "\u2013" : result;
        }

        // ── What's new digest ─────────────────────────────────────────────────

        /// <summary>Entries rendered in full; the rest is folded into a "+N more" line.</summary>
        public const int WhatsNewMaxSections = 6;
        private const int WhatsNewMaxBodyLength = 280;

        /// <summary>
        /// Builds the "What's new" digest sent to channels with <c>NotifyOnWhatsNew</c>: one
        /// message per batch of newly published changelog entries (newest first), one section per
        /// entry. Entry text is inline markdown authored for the docs; renderers disagree on
        /// markdown dialects (Adaptive Card vs. Slack mrkdwn vs. Discord), so it is flattened to
        /// plain text here and the links live in the action buttons instead.
        /// </summary>
        public static NotificationAlert BuildWhatsNewAlert(
            IReadOnlyList<WhatsNewFeedEntry> newEntries,
            IReadOnlyDictionary<string, string>? docsUrls,
            string portalWhatsNewUrl)
        {
            if (newEntries == null) throw new ArgumentNullException(nameof(newEntries));
            if (newEntries.Count == 0) throw new ArgumentException("At least one entry is required.", nameof(newEntries));

            var ordered = newEntries.OrderByDescending(e => e.AddedUtc).ToList();
            var platformCount = ordered.Count(e => e.Channel == WhatsNewFeed.PlatformChannel);
            var agentCount = ordered.Count - platformCount;

            var alert = new NotificationAlert
            {
                EventType = "whats_new",
                Title = "\ud83c\udd95 What's new in Autopilot Monitor",
                Summary = BuildWhatsNewSummary(ordered.Count, platformCount, agentCount),
                Severity = NotificationSeverity.Info,
                ThemeColor = "0078D4",
            };

            foreach (var entry in ordered.Take(WhatsNewMaxSections))
            {
                var channelLabel = entry.Channel == WhatsNewFeed.AgentChannel ? "Agent" : "Platform";
                var heading = $"{channelLabel} \u00b7 {entry.AddedUtc:MMM d, yyyy}";
                var title = StripInlineMarkdown(entry.Title);
                if (!string.IsNullOrEmpty(title))
                    heading += $" \u2014 {title}";

                alert.Sections.Add(new NotificationSection
                {
                    Title = heading,
                    Text = Truncate(StripInlineMarkdown(entry.Body), WhatsNewMaxBodyLength),
                });
            }

            var remaining = ordered.Count - WhatsNewMaxSections;
            if (remaining > 0)
            {
                alert.Sections.Add(new NotificationSection
                {
                    Title = string.Empty,
                    Text = $"+ {remaining} more update{(remaining == 1 ? "" : "s")} \u2014 see the full changelog.",
                });
            }

            alert.Actions.Add(new NotificationAction { Type = "openUrl", Title = "Open What's new", Url = portalWhatsNewUrl });

            // Changelog button for the channel with the most new entries (platform on a tie).
            var primaryChannel = agentCount > platformCount ? WhatsNewFeed.AgentChannel : WhatsNewFeed.PlatformChannel;
            if (docsUrls != null && docsUrls.TryGetValue(primaryChannel, out var docsUrl) && !string.IsNullOrWhiteSpace(docsUrl))
                alert.Actions.Add(new NotificationAction { Type = "openUrl", Title = "Full changelog", Url = docsUrl });

            return alert;
        }

        private static string BuildWhatsNewSummary(int total, int platformCount, int agentCount)
        {
            var parts = new List<string>(2);
            if (platformCount > 0) parts.Add($"{platformCount} platform");
            if (agentCount > 0) parts.Add($"{agentCount} agent");
            var breakdown = parts.Count == 2 ? $" ({string.Join(", ", parts)})" : string.Empty;
            return $"{total} new update{(total == 1 ? "" : "s")}{breakdown} just went live in the portal.";
        }

        // ── Service announcement ──────────────────────────────────────────────

        public const string ServiceAnnouncementEventType = "service_announcement";
        private const int ServiceAnnouncementMaxTextLength = 600;

        /// <summary>
        /// Builds the message for ONE new entry of the docs' Service Announcements page, sent to
        /// channels with <c>NotifyOnServiceAnnouncements</c>. The text is the entry's lead
        /// paragraph, flattened to plain text like the What's new digest; the button opens the
        /// whole entry, with <paramref name="pageUrl"/> as the fallback when the entry carries no
        /// usable link. Severity follows the entry's type: Breaking and Known Issue warn,
        /// Resolved reads as success, every other type informs.
        /// </summary>
        public static NotificationAlert BuildServiceAnnouncementAlert(WhatsNewFeedEntry entry, string? pageUrl)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            var kind = StripInlineMarkdown(entry.Kind);
            var date = entry.AddedUtc.ToString("MMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);
            var severity = ServiceAnnouncementSeverity(kind);

            var alert = new NotificationAlert
            {
                EventType = ServiceAnnouncementEventType,
                Title = $"📢 {StripInlineMarkdown(entry.Title)}",
                Summary = kind.Length == 0 ? $"Service announcement · {date}" : $"Service announcement · {kind} · {date}",
                Severity = severity,
                ThemeColor = severity switch
                {
                    NotificationSeverity.Warning => "FFA500",
                    NotificationSeverity.Success => "00B050",
                    _ => "0078D4",
                },
            };

            var lead = LeadParagraph(entry.Body);
            if (lead.Length > 0)
                alert.Sections.Add(new NotificationSection { Title = string.Empty, Text = Truncate(lead, ServiceAnnouncementMaxTextLength) });

            var link = WebLink.IsHttps(entry.Link) ? entry.Link : pageUrl;
            if (WebLink.IsHttps(link))
                alert.Actions.Add(new NotificationAction { Type = "openUrl", Title = "Read the announcement", Url = link });

            return alert;
        }

        private static NotificationSeverity ServiceAnnouncementSeverity(string kind)
        {
            if (kind.Equals("Breaking", StringComparison.OrdinalIgnoreCase) || kind.Equals("Known Issue", StringComparison.OrdinalIgnoreCase))
                return NotificationSeverity.Warning;
            return kind.Equals("Resolved", StringComparison.OrdinalIgnoreCase) ? NotificationSeverity.Success : NotificationSeverity.Info;
        }

        /// <summary>The first non-blank paragraph of a feed body, list items as bullets, flattened to plain text.</summary>
        private static string LeadParagraph(string? body)
        {
            var first = (body ?? string.Empty)
                .Replace("\r\n", "\n")
                .Split(new[] { "\n\n" }, StringSplitOptions.None)
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
            return first == null
                ? string.Empty
                : StripInlineMarkdown(System.Text.RegularExpressions.Regex.Replace(first, @"(?m)^\s*\* ", "• "));
        }

        /// <summary>
        /// Flattens the docs' inline markdown: <c>[label](url)</c> → label, <c>**x**</c>/<c>__x__</c> → x,
        /// <c>`x`</c> → x, <c>*x*</c>/<c>_x_</c> → x. Null-safe; whitespace is collapsed.
        /// </summary>
        internal static string StripInlineMarkdown(string? markdown)
        {
            if (string.IsNullOrWhiteSpace(markdown))
                return string.Empty;

            var text = markdown!;
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\[([^\]]+)\]\([^)]*\)", "$1");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\*\*(.+?)\*\*", "$1");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"__(.+?)__", "$1");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"`([^`]*)`", "$1");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<![\w*])\*(?!\s)(.+?)(?<!\s)\*(?![\w*])", "$1");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"(?<![\w_])_(?!\s)(.+?)(?<!\s)_(?![\w_])", "$1");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
            return text.Trim();
        }

        private static string Truncate(string text, int maxLength)
            => text.Length <= maxLength ? text : text[..(maxLength - 1)].TrimEnd() + "\u2026";
    }
}
