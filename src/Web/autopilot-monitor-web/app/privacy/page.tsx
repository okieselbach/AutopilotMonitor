import { LandingNavbar } from "../../components/landing/LandingNavbar";
import { SiteFooter } from "../../components/SiteFooter";
import { DOCS_URL, IMPRINT_URL } from "@/lib/config";

const LAST_UPDATED = "24 December 2026";
// Public GitBook paths: the "Trust & Security" group publishes under trust-and-security/, not the repo folder trust/.
const DOCS_SECURITY_FAQ = `${DOCS_URL}/trust-and-security/security-faq`;
const DOCS_DATA_FLOWS = `${DOCS_URL}/trust-and-security/data-flows`;
const DOCS_DATA_CONTROL = `${DOCS_URL}/trust-and-security/data-control-and-retention`;
const DOCS_DPA = `${DOCS_URL}/legal/data-privacy-agreement-dpa`;

function DocsLink({ href, children }: { href: string; children: React.ReactNode }) {
  return (
    <a
      href={href}
      target="_blank"
      rel="noopener noreferrer"
      className="text-[var(--lp-accent-ink)] hover:opacity-80 underline"
    >
      {children}
    </a>
  );
}

export default function PrivacyPage() {
  return (
    <div className="landing-v2 min-h-screen bg-[var(--lp-bg)]">
      <LandingNavbar />
      <header className="px-4 sm:px-6 lg:px-8 pt-14 sm:pt-16">
        <div className="max-w-7xl mx-auto">
          <p className="text-[11px] font-semibold uppercase tracking-[0.24em] text-[var(--lp-ink-faint)]">Legal</p>
          <h1 className="mt-3 text-3xl sm:text-4xl font-bold tracking-tight text-[var(--lp-ink)]">
            Privacy Policy
          </h1>
        </div>
      </header>
      <main className="max-w-7xl mx-auto px-4 sm:px-6 lg:px-8 py-8 space-y-6 text-[15px]">
        <div className="bg-[var(--lp-surface)] border border-[var(--lp-line-soft)] rounded-xl p-6 space-y-4">
          <p className="text-sm text-gray-500">Last updated: {LAST_UPDATED}</p>
          <p className="text-gray-700">
            Autopilot Monitor collects technical telemetry about Windows Autopilot enrollments so that IT teams can see
            what happened during a device provisioning and why it failed. This policy explains what is collected, where it
            is stored, who can reach it, and how long it is kept. The technical detail behind every statement here is
            published in the <DocsLink href={DOCS_SECURITY_FAQ}>Security &amp; Privacy FAQ</DocsLink>.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">Roles: Who Is Responsible for What</h2>
          <p className="text-gray-700">
            For enrollment telemetry, <strong>your organization is the controller and Autopilot Monitor acts as your
            processor</strong>. You decide which devices are monitored, what additional data your gather rules collect,
            how long it is retained, and when it is deleted.
          </p>
          <p className="text-gray-700">
            For operating the service itself — administrator accounts, the audit trail of portal actions, operational
            telemetry, and the <a href="#email-updates" className="text-[var(--lp-accent-ink)] hover:opacity-80 underline">e-mail
            updates</a> portal users subscribe to — <strong>glueckkanja AG</strong> is the controller.
          </p>
          <p className="text-gray-700">
            glueckkanja AG, a German company certified to ISO/IEC 27001, operates Autopilot Monitor for{" "}
            <strong>both plans</strong> — the same service, the same infrastructure, the same protection measures. Company
            details are in the <a href={IMPRINT_URL} target="_blank" rel="noopener noreferrer" className="text-[var(--lp-accent-ink)] hover:opacity-80 underline">Imprint</a>.
            The project is maintained by Oliver Kieselbach, who acts in that role on behalf of glueckkanja AG and is the
            contact for the open-source project and the Community edition.
          </p>
          <p className="text-gray-700">
            The <strong>data processing agreement (DPA / AVV)</strong> with glueckkanja AG is{" "}
            <DocsLink href={DOCS_DPA}>published</DocsLink> and applies to both plans. Your organization accepts it when
            it signs up, and the accepted version is recorded with your tenant. Where you have concluded an individually
            signed data processing agreement with us, that agreement prevails.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">What We Collect</h2>
          <h3 className="text-lg font-medium text-gray-800 mt-4">From enrolling devices</h3>
          <ul className="list-disc list-inside space-y-2 text-gray-700 ml-4">
            <li><strong>Device identity</strong> — serial number, device name, manufacturer, model, and the Entra ID tenant the device enrolls into</li>
            <li><strong>Enrollment progress</strong> — phases, ESP stages, application and script results, policy activity, Windows updates installed during the enrollment, reboots, timings, and failure codes</li>
            <li><strong>Device context</strong> — OS build, hardware characteristics, disk and network state, plus whatever your own gather rules request; with the ConfigMgr Watcher enabled, also whether the Configuration Manager client is installed (service state, version, site code)</li>
            <li><strong>Approximate location</strong> — country, region, city, approximate coordinates, and the network the device reaches the internet through (operator name and AS number), if geolocation is enabled for your tenant</li>
          </ul>

          <h3 className="text-lg font-medium text-gray-800 mt-4">From your tenant&apos;s Autopilot registration</h3>
          <ul className="list-disc list-inside space-y-2 text-gray-700 ml-4">
            <li><strong>Autopilot registration</strong> — when Autopilot device validation admits a device, the group tag, purchase order identifier, Autopilot device name, object ID, and whether a user is assigned, as Intune records them; the assigned user&apos;s name is not stored</li>
          </ul>

          <h3 className="text-lg font-medium text-gray-800 mt-4">From portal users</h3>
          <ul className="list-disc list-inside space-y-2 text-gray-700 ml-4">
            <li>Sign-in identity from Microsoft Entra ID — user principal name, object ID, display name, and tenant ID</li>
            <li>Audit records of administrative actions, including who performed them and when</li>
            <li>Content you choose to enter about a session — report comments and annotations (a verdict on the analysis plus notes) — stored with your tenant&apos;s data and attributed to the author</li>
            <li>If you pair a device for push notifications: its name, platform, push endpoint and encryption keys, the receiver app version, delivery times, and your user principal name and object ID — kept until the device is unpaired, and removed automatically when you stop signing in to the portal. The notification history stays on the device.</li>
            <li>If you subscribe to <a href="#email-updates" className="text-[var(--lp-accent-ink)] hover:opacity-80 underline">e-mail updates</a>: the address you enter, the topics you choose, and when you asked and when you confirmed</li>
            <li>Operational request telemetry used to run and support the service</li>
            <li>A <strong>contact address</strong> and <strong>company name</strong> for your tenant, if provided</li>
          </ul>
          <p className="text-gray-700">
            The contact address and company name are used <strong>only to reach and identify you about this service</strong> — a
            technical problem affecting your tenant, a security matter, a support request, or a change that needs an
            administrator&apos;s attention — and the company name also names your tenant in the alerts your own notification
            channels and paired devices receive. They are never used for marketing and never shared. Both are optional on the
            Community plan and required before a Pro trial. Your administrators set and change them under Settings →
            Tenant → Contact, and clearing a field removes it. Where an organization gave a notification address during sign-up
            (tenant activation), that address is copied once as the initial contact and is yours to change from then on.
          </p>
          <p className="text-gray-700">
            Your Entra ID profile photo, where one exists, is loaded by your browser directly from Microsoft Graph to show
            it in the portal header. It stays in your browser session and is never sent to or stored by the service.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">What We Do Not Collect</h2>
          <p className="text-gray-700">
            During Autopilot provisioning the user signs in once to start the process and then does not interact with the
            device while it provisions. The agent captures <strong>no browsing history, no file or document content, no
            keystrokes, no screen content, and no application usage tracking</strong>. It removes itself when enrollment
            finishes. The service is designed for operational transparency, not user surveillance.
          </p>
          <p className="text-gray-700">
            Gather rules cannot be used to widen this: <code className="text-sm bg-gray-100 px-1 py-0.5 rounded">C:\Users</code>{" "}
            is always blocked for privacy reasons, and downloading files, creating users, manipulating boot configuration,
            and establishing persistence are hard-blocked and cannot be enabled by configuration.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">IP Addresses and Geolocation</h2>
          <p className="text-gray-700">
            Geolocation is a tenant setting and is <strong>enabled by default</strong>. While it is enabled:
          </p>
          <ul className="list-disc list-inside space-y-2 text-gray-700 ml-4">
            <li>The <strong>session record</strong> stores only the derived location — country, region, city, approximate coordinates, and the network operator with its AS number. The IP is deliberately excluded from the location event shown in the timeline.</li>
            <li>The <strong>outbound public IP is additionally stored once per session as a separate diagnostic event.</strong> It is hidden from the timeline view by default, but it is retained and queryable, and it expires with your retention period like any other event.</li>
            <li>Service request telemetry does not carry device IP addresses; the platform masks them and the application never sets them.</li>
            <li>A source IP is also stored on <strong>distress reports</strong> — the emergency channel an agent uses to report that it is failing — as part of that incident record.</li>
          </ul>
          <p className="text-gray-700">
            <strong>Disabling geolocation stops the location lookup and the public IP record</strong> — the first two
            points above. It is a tenant setting, and only the Geographic Performance view is affected. The device&apos;s
            local network configuration, such as its network adapters&apos; addresses, is part of the device context
            regardless of this setting.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">Where Your Data Is Stored</h2>
          <p className="text-gray-700">
            All customer data — sessions, events, configuration, audit logs, diagnostics, and backups — is stored in
            Microsoft Azure in <strong>Germany West Central</strong>. The only component outside that region is the portal
            front-end, served as static assets from West Europe; it stores no customer data. There is no cross-region
            replication and no transfer of customer data outside the EU by the platform.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">Who Can Access Your Data</h2>
          <p className="text-gray-700">
            Your data is not sold, and it is not shared with third parties for their own purposes. Access is limited to:
          </p>
          <ul className="list-disc list-inside space-y-2 text-gray-700 ml-4">
            <li><strong>Authenticated users in your own tenant</strong>, according to their role — Admin, Operator, Viewer, or a role-less Member limited to the Progress Portal</li>
            <li><strong>Platform operators</strong> — Global Admin for operations and support, and Global Reader for read-only support with configuration secrets redacted</li>
            <li><strong>Delegated (MSP) administrators you or your provider have been granted</strong> — read-only, limited to exactly the tenants in scope, with configuration secrets redacted, with every grant and revocation written to <em>your</em> tenant&apos;s audit log so you can always see who was given access to your data, and with their AI (MCP) requests into your tenant counted against the managing organization&apos;s own MCP budget, never against yours</li>
          </ul>
          <p className="text-gray-700">
            Delegated administration is a Pro capability and is off unless explicitly granted. Full detail on the
            isolation model is in the <DocsLink href={DOCS_SECURITY_FAQ}>Security &amp; Privacy FAQ</DocsLink>.
          </p>
          <p className="text-gray-700">
            <strong>Comparison with other organizations.</strong> Fleet Health shows each organization how its
            enrollments compare with those of other organizations of the same kind. To do this, the service combines
            figures per organization, such as the median enrollment time, into anonymous comparison values. A value
            appears only when at least 10 other organizations contribute to it. It never names an organization and never
            shows another organization&apos;s figures, devices, users or sessions. Your own figures over the months follow
            your retention period; the anonymous comparison values are kept for up to 12 months.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">External Services</h2>
          <p className="text-gray-700">
            <strong>Microsoft Azure is the only place your data is stored.</strong> Mailchimp Transactional (Mandrill)
            delivers the welcome email when a tenant is activated and the farewell email after offboarding — it receives
            an administrator&apos;s email address and the tenant domain, never enrollment telemetry — and the e-mail
            updates, for which it receives the subscriber&apos;s address and public product news only. Open and click
            tracking is disabled. Vulnerability reference data is read inbound from NVD, the CISA KEV
            catalog, MSRC, and the FIRST EPSS service; nothing about your environment is sent to them — the NVD
            and EPSS lookups carry only public identifiers from the shared reference cache: a product identifier
            or a CVE number.
          </p>
          <p className="text-gray-700">
            Further connections exist only because you configure them: your own Azure storage account for diagnostics,
            notification channels such as Teams, Slack, Discord, a generic webhook, or push notifications to devices your
            admins and operators pair, and your own AI assistant if a user connects one through the MCP integration. A push notification
            is encrypted end to end for the receiving device and travels through the push service of its platform (Apple,
            Google, Microsoft or Mozilla), which sees only ciphertext and delivery metadata. The platform itself makes no
            calls to any AI or LLM provider.{" "}
            <DocsLink href={DOCS_DATA_FLOWS}>Data Flows &amp; External Services</DocsLink> maps every outbound connection
            and what it carries. The <DocsLink href={DOCS_DPA}>data processing agreement</DocsLink> is the authoritative
            document for the parties engaged and the terms of their engagement; its list of sub-processors names them.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">Diagnostics Uploads</h2>
          <p className="text-gray-700">
            Diagnostics upload is <strong>off by default</strong>. When enabled, the default destination is{" "}
            <strong>your own Azure storage account</strong> — the package never reaches our infrastructure. Hosted upload
            exists as an alternative. It takes an explicit administrator action to turn it on, and in the portal that
            action always comes with a clearly marked disclosure that data leaves your tenant. It is never enabled
            silently. One explicit exception: when an administrator submits a session report
            for analysis and chooses to include the session&apos;s uploaded diagnostics archive, a copy of that package
            is stored with the report so it remains available for the investigation.
          </p>
          <p className="text-gray-700">
            Once upload is configured, an <strong>Admin or Operator in your own tenant</strong> can also request a
            package on demand from an enrollment that is still running, instead of waiting for it to finish. It collects
            exactly what the automatic package collects — the configured paths, nothing wider — the device only acts on
            the request when the agent next checks in, and both the request and its outcome appear as events on that
            session&apos;s timeline. Viewers and Progress-Portal members cannot trigger it, and it does nothing on a
            tenant that has no upload destination configured.
          </p>

          <h2 id="email-updates" className="text-lg font-semibold text-gray-900 mt-6 scroll-mt-20">E-mail Updates</h2>
          <p className="text-gray-700">
            Portal users with an Admin, Operator or Viewer role can subscribe under Help (?) → E-mail updates to get
            What&apos;s new (new features and fixes) and service announcements (incidents, maintenance and changes that may
            need action, including advance notice of changes to the data processing agreement) by email. glueckkanja AG is
            the controller for these emails. The legal basis is <strong>your consent</strong> (Art. 6(1)(a) GDPR): nothing
            is sent until you open the confirmation link we send to the address you enter and confirm.
          </p>
          <ul className="list-disc list-inside space-y-2 text-gray-700 ml-4">
            <li><strong>What is stored</strong> — the address, the topics you choose, your Entra tenant ID and object ID, when you asked and when you confirmed (the record of your consent), and the token of your unsubscribe link. Until you confirm, the confirmation code is stored only as a hash.</li>
            <li><strong>What the emails contain</strong> — public product news only: the same entries the documentation publishes. They never carry data from your tenant, its sessions or its devices.</li>
            <li><strong>Withdrawing consent</strong> — at any time, through the unsubscribe link in every email, the unsubscribe button of your mail app where it shows one, or Help (?) → E-mail updates in the portal. The withdrawal does not affect the lawfulness of the emails sent before it.</li>
            <li><strong>How long it is kept</strong> — until you unsubscribe, your organization offboards its tenant, or the mail provider permanently refuses the address, for example because the mailbox no longer exists. Losing your portal role does not end a subscription. A request nobody confirms is deleted after 48 hours. To prevent misuse, the number of confirmation emails sent to you in the last 24 hours outlives the subscription, without the address, until those 24 hours have passed.</li>
          </ul>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">How Long We Keep Data</h2>
          <p className="text-gray-700">
            Retention is <strong>configured by you per tenant, defaulting to 90 days</strong> — 7 to 90 days on the
            Community plan and 7 to 365 days on Pro. Expired sessions are purged automatically. You additionally
            control:
          </p>
          <ul className="list-disc list-inside space-y-2 text-gray-700 ml-4">
            <li><strong>Delete session</strong> — remove an individual monitoring session on demand</li>
            <li><strong>Offboard tenant</strong> — remove your tenant&apos;s data and configuration from the service entirely, as a verified multi-phase cascade</li>
          </ul>
          <p className="text-gray-700">
            Two things intentionally outlive tenant offboarding, neither of which contains enrollment telemetry:
          </p>
          <ul className="list-disc list-inside space-y-2 text-gray-700 ml-4">
            <li><strong>Product feedback</strong> you submitted — it is not tied to enrollment data and is what improves the product.</li>
            <li><strong>Custom rules</strong> you created are kept for 90 days so they can be restored if you return, then deleted. They never enter the community rule pool from there: a rule reaches the pool only when a Tenant Admin submits it from the portal and grants the licence for it. A submitted rule is published anonymously unless you choose a credit — your organization name or a name you enter — which then appears as the rule&apos;s author for every tenant.</li>
          </ul>
          <p className="text-gray-700">
            Either can be removed on request. Every retention period, the backup scope and what outlives offboarding
            are listed in <DocsLink href={DOCS_DATA_CONTROL}>Data Control, Retention &amp; Backups</DocsLink>.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">How Your Data Is Protected</h2>
          <ul className="list-disc list-inside space-y-2 text-gray-700 ml-4">
            <li><strong>Device authentication by mutual TLS</strong> using the Intune MDM client certificate, validated against pinned Intune root CAs rather than the operating system trust store — and rejected if no trust anchor loads</li>
            <li><strong>Device validation via Microsoft Graph</strong> — only devices your tenant actually knows are accepted (Windows Autopilot registration, corporate device identifiers, device association, the Windows 365 Cloud PC inventory, or the Intune enrollment of the certificate&apos;s device, as enabled per tenant), with an optional hardware allow-list on top</li>
            <li><strong>Session binding</strong> — each enrollment session is bound to the device that started it, and no other device can write into it</li>
            <li><strong>Entra ID authentication</strong> for portal users with a restricted signing-algorithm allow-list and identity PII logging disabled</li>
            <li><strong>Fail-closed authorization</strong> — every API route must be registered with an access policy; an unregistered route is unreachable</li>
            <li><strong>Structural tenant isolation</strong> — storage partitioning by tenant, with the tenant identity taken from the validated token and never from a client-supplied header</li>
            <li><strong>Encryption</strong> — HTTPS with a TLS 1.2 floor in transit, Azure Storage encryption at rest with platform-managed keys; push notifications are encrypted end to end for the paired device (RFC 8291)</li>
            <li><strong>Managed identity instead of storage keys</strong>, and secret-less OIDC deployment pipelines</li>
            <li><strong>Rate limiting</strong> per device, per portal user, and per MCP user, and an event limit per enrollment session that pauses a device&apos;s uploads when it sends far more than an enrollment needs</li>
            <li><strong>Verifiable agent binaries</strong> — Authenticode-signed scripts and binaries, third-party libraries only with their vendor&apos;s own signature, a catalog signed by glueckkanja AG that lists every file of the agent package and is checked on the device before anything runs, Sigstore build attestation, and SHA-256 verification at download, through an independent backend cross-check, and at runtime</li>
            <li><strong>Manifest-first deletion</strong> — what will be deleted is captured, restorably, before anything is removed</li>
          </ul>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">Your Rights</h2>
          <p className="text-gray-700">
            Where the GDPR applies, you have the right to access, correction, deletion, restriction of processing,
            portability, and to object to processing. Consent you gave for the e-mail updates can be withdrawn at any time
            in the portal or through the unsubscribe link of any of those emails. We act on such requests within the
            statutory time limits. In
            practice most requests resolve immediately in the portal, because deletion of individual sessions, full tenant
            offboarding, and the retention period are all controls you hold yourself.
          </p>
          <p className="text-gray-700">
            Where Autopilot Monitor acts as your processor, requests from your own employees should be directed to your
            organization; we support you in fulfilling them.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">Changes to This Policy</h2>
          <p className="text-gray-700">
            Material changes are reflected in the &quot;last updated&quot; date above and announced through the service
            announcements in the portal. Changes to the data processing agreement and its list of sub-processors are
            announced in advance, as that agreement sets out.
          </p>

          <h2 className="text-lg font-semibold text-gray-900 mt-6">Contact</h2>
          <p className="text-gray-700">
            For privacy questions or a data subject request, contact glueckkanja AG using
            the details in the <a href={IMPRINT_URL} target="_blank" rel="noopener noreferrer" className="text-[var(--lp-accent-ink)] hover:opacity-80 underline">Imprint</a>.
            For the open-source project and the Community edition you can also reach the maintainer via{" "}
            <a href="https://www.linkedin.com/in/oliver-kieselbach" target="_blank" rel="noopener noreferrer" className="text-[var(--lp-accent-ink)] hover:opacity-80 underline">LinkedIn</a>{" "}
            or open a{" "}
            <a href="https://github.com/okieselbach/AutopilotMonitor/issues" target="_blank" rel="noopener noreferrer" className="text-[var(--lp-accent-ink)] hover:opacity-80 underline">GitHub issue</a>.
          </p>
        </div>
      </main>
      <SiteFooter />
    </div>
  );
}
