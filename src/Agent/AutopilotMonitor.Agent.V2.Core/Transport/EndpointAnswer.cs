#nullable enable
using System;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Shared.Models;

namespace AutopilotMonitor.Agent.V2.Core.Transport
{
    /// <summary>
    /// What one call showed about the address it went to. Two questions are kept apart:
    /// <see cref="ProvesEndpoint"/> settles the choice between two addresses at start, where an
    /// unexplained error of the backend still sends the agent to the other address;
    /// <see cref="BackendAnswered"/> is what a running agent counts, and there only a call
    /// without any answer of the backend speaks against the address.
    /// </summary>
    internal sealed class EndpointAnswer
    {
        internal const int MaxDetailLength = 200;

        private static readonly EndpointAnswer Proof =
            new EndpointAnswer(backendAnswered: true, provesEndpoint: true, failureReason: null, detail: null);

        private EndpointAnswer(bool backendAnswered, bool provesEndpoint, string? failureReason, string? detail)
        {
            BackendAnswered = backendAnswered;
            ProvesEndpoint = provesEndpoint;
            FailureReason = failureReason;
            Detail = detail;
        }

        /// <summary>
        /// False for a transport failure and for a non-2xx answer without the backend's correlation
        /// echo. A 2xx is never held against the address, echo or not: no caller acts on a
        /// missing echo of a 2xx.
        /// </summary>
        public bool BackendAnswered { get; }

        /// <summary>
        /// True when the backend accepted the call, gave its verdict on the device (401, 403) or
        /// said it is busy (429, 503). The address works; what the answer means is the caller's.
        /// </summary>
        public bool ProvesEndpoint { get; }

        /// <summary>A value of <see cref="EndpointFallbackReason"/>; null when <see cref="ProvesEndpoint"/>.</summary>
        public string? FailureReason { get; }

        /// <summary>What the call hit, in one line of at most <see cref="MaxDetailLength"/> characters.</summary>
        public string? Detail { get; }

        /// <summary>
        /// True when something on the network path answered in place of the backend or presented
        /// its own certificate: the next try at the same address meets it again. Every other
        /// failure (name, connection, handshake, time limit, an error or a stopped app on the
        /// server side) can be gone by then.
        /// </summary>
        public bool PathAnsweredInstead =>
            FailureReason == EndpointFallbackReason.ServerCertificate
            || FailureReason == EndpointFallbackReason.ClientCertificateNotReceived
            || FailureReason == EndpointFallbackReason.ForeignResponse;

        /// <summary>The call ended without a response.</summary>
        /// <param name="describedAs">The caller's own description of the failure; null = derived here.</param>
        public static EndpointAnswer ForFailure(Exception failure, string? describedAs = null)
        {
            if (failure == null) throw new ArgumentNullException(nameof(failure));

            // A rejected server certificate is described with its issuer, which is the evidence
            // for TLS inspection; every other failure with its status and native code.
            var detail = describedAs
                ?? (failure is BackendServerCertificateException
                    ? failure.Message
                    : TransportErrorCodes.DescribeSendFailure(failure));
            return new EndpointAnswer(backendAnswered: false, provesEndpoint: false, ReasonFor(failure), Cap(detail));
        }

        /// <summary>
        /// Classifies a response. Reads the head of the body only when the response does not carry
        /// the echo of <paramref name="sentCorrelationId"/>; the content stays readable for the caller.
        /// </summary>
        public static async Task<EndpointAnswer> ForResponseAsync(HttpResponseMessage response, string? sentCorrelationId)
        {
            if (response == null) throw new ArgumentNullException(nameof(response));

            var status = (int)response.StatusCode;
            if (ResponseOriginClassifier.EchoesCorrelationId(response, sentCorrelationId))
            {
                return response.IsSuccessStatusCode || IsVerdictOrBusy(response.StatusCode)
                    ? Proof
                    : new EndpointAnswer(backendAnswered: true, provesEndpoint: false, EndpointFallbackReason.ServerError, $"http {status}");
            }

            var body = await ResponseOriginClassifier.ReadBodyPrefixAsync(response).ConfigureAwait(false);
            var classification = ResponseOriginClassifier.Classify(response, sentCorrelationId, body);
            var detail = Cap(classification.PageTitle == null
                ? $"http {status} without the backend's echo"
                : $"http {status} without the backend's echo, page \"{classification.PageTitle}\"");

            if (response.IsSuccessStatusCode)
            {
                // Every 2xx body of the backend is a JSON object. Anything else is a page that
                // something on the network path served with 200.
                return LooksLikeJsonObject(body)
                    ? Proof
                    : new EndpointAnswer(backendAnswered: true, provesEndpoint: false, EndpointFallbackReason.ForeignResponse, detail);
            }

            string reason;
            if (classification.Origin == ResponseOrigin.PlatformStopped)
                reason = EndpointFallbackReason.EndpointStopped;
            else if (classification.ForeignReason == ResponseClassification.ClientCertificateRequired)
                reason = EndpointFallbackReason.ClientCertificateNotReceived;
            else if (status >= 500)
                reason = EndpointFallbackReason.ServerError;
            else
                reason = EndpointFallbackReason.ForeignResponse;

            return new EndpointAnswer(backendAnswered: false, provesEndpoint: false, reason, detail);
        }

        private static bool IsVerdictOrBusy(HttpStatusCode status) =>
            status == HttpStatusCode.Unauthorized
            || status == HttpStatusCode.Forbidden
            || status == (HttpStatusCode)429
            || status == HttpStatusCode.ServiceUnavailable;

        private static bool LooksLikeJsonObject(string? body) =>
            !string.IsNullOrWhiteSpace(body) && body!.TrimStart()[0] == '{';

        // Order matters: a rejected certificate and an expired time limit also surface as the
        // generic handshake and connection failures further down.
        private static string ReasonFor(Exception failure)
        {
            if (failure is BackendServerCertificateException
                || TransportErrorCodes.HasWebStatus(failure, WebExceptionStatus.TrustFailure))
                return EndpointFallbackReason.ServerCertificate;

            if (ChainHas<OperationCanceledException>(failure)
                || ChainHas<TimeoutException>(failure)
                || TransportErrorCodes.HasWebStatus(failure, WebExceptionStatus.Timeout)
                || TransportErrorCodes.HasWebStatus(failure, WebExceptionStatus.RequestCanceled))
                return EndpointFallbackReason.Timeout;

            if (TransportErrorCodes.HasWebStatus(failure, WebExceptionStatus.NameResolutionFailure)
                || TransportErrorCodes.HasWebStatus(failure, WebExceptionStatus.ProxyNameResolutionFailure)
                || ChainHasSocketError(failure, SocketError.HostNotFound, SocketError.NoData, SocketError.TryAgain))
                return EndpointFallbackReason.Dns;

            if (TransportErrorCodes.HasWebStatus(failure, WebExceptionStatus.SecureChannelFailure)
                || ChainHas<AuthenticationException>(failure)
                || IsSecurityPackageCode(TransportErrorCodes.InnermostNativeCode(failure)))
                return EndpointFallbackReason.Tls;

            return EndpointFallbackReason.Connect;
        }

        // Schannel reports its failures in the SSPI facility: 0x8009xxxx.
        private static bool IsSecurityPackageCode(string? nativeCode) =>
            nativeCode != null && nativeCode.StartsWith("0x8009", StringComparison.OrdinalIgnoreCase);

        private static bool ChainHas<TException>(Exception failure) where TException : Exception
        {
            for (Exception? current = failure; current != null; current = current.InnerException)
            {
                if (current is TException) return true;
            }
            return false;
        }

        private static bool ChainHasSocketError(Exception failure, params SocketError[] errors)
        {
            for (Exception? current = failure; current != null; current = current.InnerException)
            {
                if (current is SocketException socket && Array.IndexOf(errors, socket.SocketErrorCode) >= 0) return true;
            }
            return false;
        }

        private static string? Cap(string? detail) =>
            detail != null && detail.Length > MaxDetailLength ? detail.Substring(0, MaxDetailLength) : detail;
    }
}
