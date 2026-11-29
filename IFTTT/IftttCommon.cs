#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.Ifttt {

    public class IftttCommon {

        private static readonly HttpClient client = new(new SocketsHttpHandler { UseCookies = false });

        public static Task SendIftttWebhook(string body, string eventName, CancellationToken ct) =>
            SendIftttWebhook(client, body, eventName, GroundStation.GroundStationConfig.IftttWebhookKey, ct,
                message => Logger.Debug(message), message => Notification.ShowError(message));

        internal static async Task SendIftttWebhook(HttpClient transport, string body, string eventName, string key, CancellationToken ct,
            Action<string> log, Action<string> notifyError) {
            var url = $"https://maker.ifttt.com/trigger/{Uri.EscapeDataString(eventName)}/with/key/{Uri.EscapeDataString(key)}";
            using var request = new HttpRequestMessage(HttpMethod.Post, url) {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            request.Headers.UserAgent.ParseAdd(CoreUtil.UserAgent);
            log("Sending webhook to maker.ifttt.com");
            // Both the request URL and server-supplied error text can contain the private key.
            try {
                using var response = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
            } catch (HttpRequestException ex) {
                var detail = ex.StatusCode.HasValue ? $"HTTP {(int)ex.StatusCode}" : ex.HttpRequestError.ToString();
                var message = $"IFTTT webhook failed ({detail}).";
                log(message);
                notifyError(message);
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                notifyError("IFTTT webhook timed out.");
            }
        }

        public static IList<string> ValidateSettings() {
            var issues = new List<string>();

            if (string.IsNullOrEmpty(GroundStation.GroundStationConfig.IftttWebhookKey)) {
                issues.Add("IFTTT Webhooks key is missing");
            }

            return issues;
        }
    }
}
