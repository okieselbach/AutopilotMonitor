#nullable enable
using System;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace AutopilotMonitor.Agent.V2.Core.Transport
{
    /// <summary>A send whose time limit holds whatever the network stack does.</summary>
    internal static class BoundedHttpSend
    {
        /// <summary>
        /// Sends within <paramref name="timeLimit"/>. At the limit the token aborts the request,
        /// but an abort is not guaranteed to end the call at once (it can sit in name resolution
        /// or in the TLS stack), so the wait for the call ends <paramref name="abortGrace"/> later
        /// whatever it does, with a <see cref="TimeoutException"/>.
        /// </summary>
        public static async Task<HttpResponseMessage> SendWithinAsync(
            HttpClient client, HttpRequestMessage request, TimeSpan timeLimit, TimeSpan abortGrace)
        {
            // Released with the call, not with this method: the abort has to reach a call whose
            // wait has already ended.
            var cts = new CancellationTokenSource(timeLimit);
            var send = Task.Run(() => client.SendAsync(request, cts.Token));
            _ = send.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);

            var finished = await Task.WhenAny(send, Task.Delay(timeLimit + abortGrace)).ConfigureAwait(false);
            if (finished != send)
            {
                // Abandoned: observe its outcome and release a response that arrives late.
                _ = send.ContinueWith(
                    late =>
                    {
                        if (late.Status == TaskStatus.RanToCompletion) late.Result?.Dispose();
                        else { var observed = late.Exception; }
                    },
                    TaskContinuationOptions.ExecuteSynchronously);
                throw new TimeoutException(
                    $"No answer within {timeLimit.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s.");
            }

            return await send.ConfigureAwait(false);
        }
    }
}
