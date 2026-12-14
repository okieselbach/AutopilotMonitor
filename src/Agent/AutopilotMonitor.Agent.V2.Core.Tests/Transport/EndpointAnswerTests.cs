#nullable enable
using System;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading.Tasks;
using AutopilotMonitor.Agent.V2.Core.Monitoring.Transport;
using AutopilotMonitor.Agent.V2.Core.Transport;
using Xunit;

namespace AutopilotMonitor.Agent.V2.Core.Tests.Transport
{
    /// <summary>
    /// <see cref="EndpointAnswer"/>: what one call says about its address. The reason strings are
    /// written out here on purpose: they are what the backend stores and what an operator filters by.
    /// </summary>
    public sealed class EndpointAnswerTests
    {
        private const string CorrelationId = "0123456789abcdef0123456789abcdef";

        private static HttpRequestException SendFailure(Exception inner) =>
            new HttpRequestException("An error occurred while sending the request.", inner);

        private static HttpResponseMessage Response(
            HttpStatusCode status, bool echo, string? body = null, string mediaType = "application/json")
        {
            var response = new HttpResponseMessage(status);
            if (body != null) response.Content = new StringContent(body, Encoding.UTF8, mediaType);
            if (echo) response.Headers.TryAddWithoutValidation(ResponseOriginClassifier.CorrelationIdHeader, CorrelationId);
            return response;
        }

        // ------------------------------------------------------------ no response

        [Fact]
        public void A_name_that_does_not_resolve_is_dns()
        {
            var answer = EndpointAnswer.ForFailure(SendFailure(
                new WebException("The remote name could not be resolved: 'device.example'", WebExceptionStatus.NameResolutionFailure)));

            Assert.Equal("dns", answer.FailureReason);
            Assert.False(answer.BackendAnswered);
            Assert.False(answer.ProvesEndpoint);
            Assert.Contains("NameResolutionFailure", answer.Detail);
        }

        [Fact]
        public void A_host_not_found_socket_error_is_dns()
        {
            var answer = EndpointAnswer.ForFailure(SendFailure(
                new WebException("Unable to connect to the remote server",
                    new SocketException((int)SocketError.HostNotFound), WebExceptionStatus.ConnectFailure, null)));

            Assert.Equal("dns", answer.FailureReason);
        }

        [Fact]
        public void A_refused_connection_is_connect()
        {
            var answer = EndpointAnswer.ForFailure(SendFailure(
                new WebException("Unable to connect to the remote server",
                    new SocketException((int)SocketError.ConnectionRefused), WebExceptionStatus.ConnectFailure, null)));

            Assert.Equal("connect", answer.FailureReason);
            Assert.False(answer.BackendAnswered);
        }

        [Fact]
        public void A_failure_nothing_else_explains_is_connect()
        {
            Assert.Equal("connect", EndpointAnswer.ForFailure(new HttpRequestException("boom")).FailureReason);
            Assert.Equal("connect", EndpointAnswer.ForFailure(new IOException("stream closed")).FailureReason);
        }

        [Fact]
        public void An_expired_time_limit_is_timeout_however_it_surfaces()
        {
            Assert.Equal("timeout", EndpointAnswer.ForFailure(new TaskCanceledException()).FailureReason);
            Assert.Equal("timeout", EndpointAnswer.ForFailure(new OperationCanceledException()).FailureReason);
            Assert.Equal("timeout", EndpointAnswer.ForFailure(new TimeoutException("No answer within 10 s.")).FailureReason);
            Assert.Equal("timeout", EndpointAnswer.ForFailure(SendFailure(
                new WebException("The operation has timed out", WebExceptionStatus.Timeout))).FailureReason);
            Assert.Equal("timeout", EndpointAnswer.ForFailure(SendFailure(
                new WebException("The request was aborted: The request was canceled.", WebExceptionStatus.RequestCanceled))).FailureReason);
        }

        [Fact]
        public void A_failed_handshake_is_tls()
        {
            var answer = EndpointAnswer.ForFailure(SendFailure(
                new WebException("The request was aborted: Could not create SSL/TLS secure channel.", WebExceptionStatus.SecureChannelFailure)));

            Assert.Equal("tls", answer.FailureReason);
        }

        [Fact]
        public void A_security_package_error_is_tls_whatever_the_web_status()
        {
            // What a handshake broken after the request went out looks like: a receive failure
            // whose innermost exception carries the Schannel code.
            var answer = EndpointAnswer.ForFailure(SendFailure(
                new WebException("The underlying connection was closed: An unexpected error occurred on a receive.",
                    new IOException("Unable to read data from the transport connection.",
                        new Win32Exception(unchecked((int)0x80090326))),
                    WebExceptionStatus.ReceiveFailure, null)));

            Assert.Equal("tls", answer.FailureReason);
            Assert.Contains("0x80090326", answer.Detail);
        }

        [Fact]
        public void A_native_error_outside_the_security_package_is_not_tls()
        {
            var answer = EndpointAnswer.ForFailure(SendFailure(
                new WebException("The underlying connection was closed.",
                    new IOException("Unable to read data.", new Win32Exception(10054)),
                    WebExceptionStatus.ReceiveFailure, null)));

            Assert.Equal("connect", answer.FailureReason);
        }

        [Fact]
        public void An_authentication_failure_of_the_stack_is_tls()
        {
            var answer = EndpointAnswer.ForFailure(SendFailure(
                new WebException("The underlying connection was closed.",
                    new AuthenticationException("A call to SSPI failed, see inner exception."),
                    WebExceptionStatus.SendFailure, null)));

            Assert.Equal("tls", answer.FailureReason);
        }

        [Fact]
        public void An_untrusted_server_certificate_is_server_certificate_not_tls()
        {
            var untrusted = SendFailure(
                new WebException("The underlying connection was closed: Could not establish trust relationship for the SSL/TLS secure channel.",
                    new AuthenticationException("The remote certificate is invalid according to the validation procedure."),
                    WebExceptionStatus.TrustFailure, null));

            Assert.Equal("server_certificate", EndpointAnswer.ForFailure(untrusted).FailureReason);
        }

        [Fact]
        public void A_named_certificate_rejection_keeps_its_finding_as_the_detail()
        {
            var inner = SendFailure(new WebException("trust", WebExceptionStatus.TrustFailure));
            var rejection = new BackendServerCertificateException(
                "Server certificate for 'device.example' issued by 'CN=Example Inspection CA' was rejected.", inner, rejection: null!);

            var answer = EndpointAnswer.ForFailure(rejection);

            Assert.Equal("server_certificate", answer.FailureReason);
            Assert.Equal("Server certificate for 'device.example' issued by 'CN=Example Inspection CA' was rejected.", answer.Detail);
        }

        [Fact]
        public void The_detail_is_capped()
        {
            var answer = EndpointAnswer.ForFailure(new HttpRequestException(new string('x', 1000)));

            Assert.Equal(200, answer.Detail!.Length);
        }

        // ------------------------------------------------------------ a response with the backend's echo

        [Theory]
        [InlineData(HttpStatusCode.OK)]
        [InlineData(HttpStatusCode.NoContent)]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden)]
        [InlineData((HttpStatusCode)429)]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        public async Task The_backend_accepting_refusing_or_being_busy_proves_the_address(HttpStatusCode status)
        {
            using var response = Response(status, echo: true, body: "{}");

            var answer = await EndpointAnswer.ForResponseAsync(response, CorrelationId);

            Assert.True(answer.ProvesEndpoint);
            Assert.True(answer.BackendAnswered);
            Assert.Null(answer.FailureReason);
        }

        [Theory]
        [InlineData(HttpStatusCode.InternalServerError)]
        [InlineData(HttpStatusCode.BadGateway)]
        [InlineData(HttpStatusCode.BadRequest)]
        [InlineData(HttpStatusCode.NotFound)]
        [InlineData((HttpStatusCode)421)]
        public async Task Any_other_answer_of_the_backend_is_a_server_error_that_does_not_prove_the_address(HttpStatusCode status)
        {
            using var response = Response(status, echo: true, body: "{\"code\":\"InternalError\"}");

            var answer = await EndpointAnswer.ForResponseAsync(response, CorrelationId);

            Assert.False(answer.ProvesEndpoint);
            Assert.True(answer.BackendAnswered);
            Assert.Equal("server_error", answer.FailureReason);
            Assert.Equal($"http {(int)status}", answer.Detail);
        }

        [Fact]
        public async Task An_echo_of_another_request_is_no_echo()
        {
            using var response = Response(HttpStatusCode.Forbidden, echo: true, body: "{}");

            var answer = await EndpointAnswer.ForResponseAsync(response, "ffffffffffffffffffffffffffffffff");

            Assert.False(answer.ProvesEndpoint);
            Assert.False(answer.BackendAnswered);
        }

        // ------------------------------------------------------------ a response without the echo

        [Fact]
        public async Task A_json_object_with_200_proves_the_address_without_the_echo()
        {
            using var response = Response(HttpStatusCode.OK, echo: false, body: "  {\"configVersion\":7}");

            var answer = await EndpointAnswer.ForResponseAsync(response, CorrelationId);

            Assert.True(answer.ProvesEndpoint);
            Assert.True(answer.BackendAnswered);
        }

        [Theory]
        [InlineData("<html><head><title>Blocked</title></head><body>This site is blocked.</body></html>", "text/html")]
        [InlineData("[1,2,3]", "application/json")]
        [InlineData("", "text/plain")]
        public async Task Anything_else_with_200_and_no_echo_is_a_foreign_answer(string body, string mediaType)
        {
            using var response = Response(HttpStatusCode.OK, echo: false, body: body, mediaType: mediaType);

            var answer = await EndpointAnswer.ForResponseAsync(response, CorrelationId);

            Assert.False(answer.ProvesEndpoint);
            Assert.Equal("foreign_response", answer.FailureReason);
            // A running agent never holds a 2xx against the address.
            Assert.True(answer.BackendAnswered);
        }

        [Fact]
        public async Task A_200_without_content_and_echo_is_a_foreign_answer()
        {
            using var response = Response(HttpStatusCode.OK, echo: false);

            var answer = await EndpointAnswer.ForResponseAsync(response, CorrelationId);

            Assert.False(answer.ProvesEndpoint);
            Assert.Equal("foreign_response", answer.FailureReason);
        }

        [Fact]
        public async Task The_page_of_a_stopped_app_is_endpoint_stopped()
        {
            using var response = Response(HttpStatusCode.Forbidden, echo: false,
                body: "<html><head><title>Web App - Unavailable</title></head><body>Error 403 - This web app is stopped.</body></html>",
                mediaType: "text/html");

            var answer = await EndpointAnswer.ForResponseAsync(response, CorrelationId);

            Assert.Equal("endpoint_stopped", answer.FailureReason);
            Assert.False(answer.BackendAnswered);
            Assert.False(answer.ProvesEndpoint);
            Assert.Equal("http 403 without the backend's echo, page \"Web App - Unavailable\"", answer.Detail);
        }

        [Fact]
        public async Task The_page_that_asks_for_a_client_certificate_is_client_certificate_not_received()
        {
            using var response = Response(HttpStatusCode.Forbidden, echo: false,
                body: "<html><head><title>Web App - Unavailable</title></head><body>Error 403 - Forbidden: Client Certificate Required.</body></html>",
                mediaType: "text/html");

            var answer = await EndpointAnswer.ForResponseAsync(response, CorrelationId);

            Assert.Equal("client_certificate_not_received", answer.FailureReason);
            Assert.False(answer.BackendAnswered);
        }

        [Theory]
        [InlineData(HttpStatusCode.Forbidden)]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData((HttpStatusCode)407)]
        [InlineData((HttpStatusCode)429)]
        [InlineData(HttpStatusCode.NotFound)]
        public async Task A_client_error_without_the_echo_is_a_foreign_answer(HttpStatusCode status)
        {
            using var response = Response(status, echo: false,
                body: "<html><head><title>Access Denied</title></head><body>Blocked by policy.</body></html>", mediaType: "text/html");

            var answer = await EndpointAnswer.ForResponseAsync(response, CorrelationId);

            Assert.Equal("foreign_response", answer.FailureReason);
            Assert.False(answer.BackendAnswered);
            Assert.False(answer.ProvesEndpoint);
            Assert.Contains("Access Denied", answer.Detail);
        }

        [Theory]
        [InlineData(HttpStatusCode.InternalServerError)]
        [InlineData(HttpStatusCode.BadGateway)]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        [InlineData(HttpStatusCode.GatewayTimeout)]
        public async Task A_server_error_without_the_echo_is_a_server_error_and_no_answer_of_the_backend(HttpStatusCode status)
        {
            using var response = Response(status, echo: false, body: "Service Unavailable", mediaType: "text/plain");

            var answer = await EndpointAnswer.ForResponseAsync(response, CorrelationId);

            Assert.Equal("server_error", answer.FailureReason);
            Assert.False(answer.BackendAnswered);
            Assert.False(answer.ProvesEndpoint);
            Assert.Equal($"http {(int)status} without the backend's echo", answer.Detail);
        }

        [Fact]
        public async Task The_body_stays_readable_after_the_classification()
        {
            using var response = Response(HttpStatusCode.Forbidden, echo: false, body: "<html>Client Certificate Required</html>", mediaType: "text/html");

            await EndpointAnswer.ForResponseAsync(response, CorrelationId);

            Assert.Equal("<html>Client Certificate Required</html>", await response.Content.ReadAsStringAsync());
        }

        // ------------------------------------------------------------ what the next try meets again

        [Fact]
        public async Task An_answer_or_a_certificate_of_the_network_path_is_met_again_by_the_next_try()
        {
            using var certificateRequired = Response(HttpStatusCode.Forbidden, echo: false,
                body: "<html><body>Error 403 - Forbidden: Client Certificate Required.</body></html>", mediaType: "text/html");
            using var proxyPage = Response(HttpStatusCode.Forbidden, echo: false,
                body: "<html><body>Blocked by policy.</body></html>", mediaType: "text/html");
            using var blockPageWith200 = Response(HttpStatusCode.OK, echo: false,
                body: "<html><body>Blocked by policy.</body></html>", mediaType: "text/html");
            var untrusted = SendFailure(new WebException("trust", WebExceptionStatus.TrustFailure));

            Assert.True((await EndpointAnswer.ForResponseAsync(certificateRequired, CorrelationId)).PathAnsweredInstead);
            Assert.True((await EndpointAnswer.ForResponseAsync(proxyPage, CorrelationId)).PathAnsweredInstead);
            Assert.True((await EndpointAnswer.ForResponseAsync(blockPageWith200, CorrelationId)).PathAnsweredInstead);
            Assert.True(EndpointAnswer.ForFailure(untrusted).PathAnsweredInstead);
        }

        [Fact]
        public async Task A_failure_in_transit_or_on_the_server_side_can_be_gone_at_the_next_try()
        {
            using var stoppedApp = Response(HttpStatusCode.Forbidden, echo: false,
                body: "<html><body>Error 403 - This web app is stopped.</body></html>", mediaType: "text/html");
            using var platformError = Response(HttpStatusCode.BadGateway, echo: false, body: "Bad Gateway", mediaType: "text/plain");
            using var backendError = Response(HttpStatusCode.InternalServerError, echo: true, body: "{}");
            using var accepted = Response(HttpStatusCode.OK, echo: true, body: "{}");

            Assert.False(EndpointAnswer.ForFailure(SendFailure(new WebException("no name", WebExceptionStatus.NameResolutionFailure))).PathAnsweredInstead);
            Assert.False(EndpointAnswer.ForFailure(SendFailure(new WebException("refused", WebExceptionStatus.ConnectFailure))).PathAnsweredInstead);
            Assert.False(EndpointAnswer.ForFailure(SendFailure(new WebException("handshake", WebExceptionStatus.SecureChannelFailure))).PathAnsweredInstead);
            Assert.False(EndpointAnswer.ForFailure(new TaskCanceledException()).PathAnsweredInstead);
            Assert.False((await EndpointAnswer.ForResponseAsync(stoppedApp, CorrelationId)).PathAnsweredInstead);
            Assert.False((await EndpointAnswer.ForResponseAsync(platformError, CorrelationId)).PathAnsweredInstead);
            Assert.False((await EndpointAnswer.ForResponseAsync(backendError, CorrelationId)).PathAnsweredInstead);
            Assert.False((await EndpointAnswer.ForResponseAsync(accepted, CorrelationId)).PathAnsweredInstead);
        }
    }
}
