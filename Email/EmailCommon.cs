#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using NINA.Core.Utility;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.Email {

    internal sealed class EmailDeliverySettings {
        internal EmailProvider Provider { get; init; }
        internal Guid ProfileId { get; init; }
        internal EmailAccount Account { get; init; }
        internal string From { get; init; }
        internal string Host { get; init; }
        internal ushort Port { get; init; }
        internal string Username { get; init; }
        internal string Password { get; init; }

        internal Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct) =>
            EmailAuthentication.GetAccessTokenAsync(EmailAuthentication.Cache(ProfileId, Provider, Account),
                EmailClientRegistration.Load(Provider), Provider, Account, forceRefresh, ct);
    }

    public class EmailCommon {
        internal static readonly System.Net.Http.HttpClient MailClient = new(new HttpClientHandler { AllowAutoRedirect = false });

        public static Task SendEmail(MimeMessage message, CancellationToken ct) =>
            SendEmail(GroundStation.GroundStationConfig.CaptureEmailSettings(), message, ct);

        internal static async Task SendNotificationAsync(EmailDeliverySettings settings, string recipients, string subject, string body,
                CancellationToken ct, int smtpConnectAttempts = 1) {
            ct.ThrowIfCancellationRequested();
            var to = InternetAddressList.Parse(recipients);
            if (settings.Provider == EmailProvider.Outlook) {
                EnsureValid(settings);
                await SendOutlookNotificationAsync(to, subject, body, MailClient, settings.GetAccessTokenAsync, ct);
                return;
            }
            using var message = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = body } };
            message.To.AddRange(to);
            await SendEmail(settings, message, ct, smtpConnectAttempts);
        }

        private static string Mailer => $"Ground Station/{GroundStation.GetVersion()}, NINA/{CoreUtil.Version}";

        private static void EnsureValid(EmailDeliverySettings settings) {
            var issues = ValidateSettings(settings);
            if (issues.Count > 0) throw new InvalidOperationException(string.Join(" ", issues));
        }

        internal static async Task SendEmail(EmailDeliverySettings settings, MimeMessage message, CancellationToken ct, int smtpConnectAttempts = 1) {
            ct.ThrowIfCancellationRequested();
            EnsureValid(settings);
            if (settings.Provider != EmailProvider.Outlook) {
                message.From.Clear();
                message.From.Add(MailboxAddress.Parse(settings.From));
            }
            message.Headers.Replace("X-Mailer", Mailer);
            if (settings.Provider != EmailProvider.SMTP) {
                await SendCloudAsync(settings.Provider, message, MailClient, settings.GetAccessTokenAsync, ct);
                return;
            }

            for (int attempt = 1; ; attempt++) {
                using var smtp = new SmtpClient();
                try {
                    await smtp.ConnectAsync(settings.Host, settings.Port, SecureSocketOptions.Auto, ct);
                    if (!string.IsNullOrEmpty(settings.Username) && !string.IsNullOrEmpty(settings.Password)) {
                        await smtp.AuthenticateAsync(settings.Username, settings.Password, ct);
                    }
                } catch (Exception ex) when ((ex is SocketException or IOException) && attempt < smtpConnectAttempts) {
                    Logger.Warning($"SMTP connection to {settings.Host}:{settings.Port} failed (attempt {attempt}): {ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(attempt), ct);
                    continue;
                }
                await smtp.SendAsync(new SmtpSendRequest(message), ct);
                try {
                    await smtp.DisconnectAsync(true, ct);
                } catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) {
                    Logger.Debug("SMTP connection closed after the server accepted the message.");
                }
                return;
            }
        }

        internal static async Task SendCloudAsync(EmailProvider provider, MimeMessage message, System.Net.Http.HttpClient client,
                Func<bool, CancellationToken, Task<string>> getToken, CancellationToken ct) {
            using var mime = new MemoryStream();
            var format = FormatOptions.Default.Clone();
            format.NewLineFormat = NewLineFormat.Dos;
            bool gmail = provider == EmailProvider.Gmail;
            if (gmail) {
                await message.WriteToAsync(format, mime, ct);
            } else {
                // Only the outer sender belongs to Outlook. An attached message keeps its original sender headers.
                var headers = format.Clone();
                headers.HiddenHeaders.UnionWith([HeaderId.From, HeaderId.Sender, HeaderId.ResentFrom, HeaderId.ResentSender]);
                await message.WriteToAsync(headers, mime, headersOnly: true, ct);
                if (message.Body != null) await message.Body.WriteToAsync(format, mime, contentOnly: true, ct);
            }
            var base64 = Convert.ToBase64String(mime.GetBuffer(), 0, (int)mime.Length);
            var body = gmail ? JsonConvert.SerializeObject(new { raw = base64.TrimEnd('=').Replace('+', '-').Replace('/', '_') }) : base64;
            await SubmitCloudAsync(provider, body, gmail ? "application/json" : "text/plain", client, getToken, ct);
        }

        internal static Task SendOutlookNotificationAsync(InternetAddressList to, string subject, string text,
                System.Net.Http.HttpClient client, Func<bool, CancellationToken, Task<string>> getToken, CancellationToken ct) {
            static JObject Recipient(MailboxAddress mailbox) {
                var emailAddress = new JObject { ["address"] = mailbox.Address };
                if (!string.IsNullOrEmpty(mailbox.Name)) emailAddress["name"] = mailbox.Name;
                return new JObject { ["emailAddress"] = emailAddress };
            }
            var message = new JObject {
                ["subject"] = subject,
                ["body"] = JObject.FromObject(new { contentType = "Text", content = text }),
                ["toRecipients"] = new JArray(to.Mailboxes.Select(Recipient)),
                ["internetMessageHeaders"] = new JArray(JObject.FromObject(new { name = "x-mailer", value = Mailer }))
            };
            var body = new JObject { ["message"] = message }.ToString(Formatting.None);
            return SubmitCloudAsync(EmailProvider.Outlook, body, "application/json", client, getToken, ct);
        }

        private static async Task SubmitCloudAsync(EmailProvider provider, string body, string contentType, System.Net.Http.HttpClient client,
                Func<bool, CancellationToken, Task<string>> getToken, CancellationToken ct) {
            var url = provider == EmailProvider.Gmail ? "https://gmail.googleapis.com/gmail/v1/users/me/messages/send" : "https://graph.microsoft.com/v1.0/me/sendMail";
            var accessToken = await getToken(false, ct);
            bool refreshed = false;
            for (int attempt = 1; ; attempt++) {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                request.Content = new StringContent(body, Encoding.UTF8, contentType);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if (response.IsSuccessStatusCode) return;
                if (response.StatusCode == HttpStatusCode.Unauthorized) {
                    if (refreshed) throw new EmailReconnectRequiredException(provider);
                    accessToken = await getToken(true, ct);
                    refreshed = true;
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 3) {
                    var retry = response.Headers.RetryAfter;
                    var delay = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow ?? TimeSpan.FromSeconds(attempt);
                    if (delay <= TimeSpan.FromSeconds(30)) {
                        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
                        continue;
                    }
                }
                if (provider == EmailProvider.Outlook) throw await OutlookSubmissionErrorAsync(response, ct);
                throw new HttpRequestException($"{provider} rejected the email submission (HTTP {(int)response.StatusCode}).", null, response.StatusCode);
            }
        }

        private static async Task<HttpRequestException> OutlookSubmissionErrorAsync(HttpResponseMessage response, CancellationToken ct) {
            var codes = new List<string>();
            response.Headers.TryGetValues("request-id", out var ids);
            Guid.TryParse(ids?.FirstOrDefault(), out var requestId);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try {
                // Graph error messages may echo request data. Keep only error codes and the support request ID.
                await response.Content.LoadIntoBufferAsync(16 * 1024, timeout.Token);
                var json = JObject.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                var error = json["error"] as JObject;
                while (error != null) {
                    if (error["code"] is JValue { Value: string code } && code.Length is > 0 and <= 100 &&
                        code.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') && !codes.Contains(code)) {
                        codes.Add(code);
                    }
                    if (requestId == Guid.Empty && error["request-id"] is JValue { Value: string id }) Guid.TryParse(id, out requestId);
                    error = error.GetValue("innerError", StringComparison.OrdinalIgnoreCase) as JObject;
                }
            } catch (Exception ex) when (ex is JsonException or HttpRequestException or IOException ||
                                         (ex is OperationCanceledException && !ct.IsCancellationRequested)) {
                // A missing or unreadable error body still leaves the HTTP status and response headers.
            }
            ct.ThrowIfCancellationRequested();
            var status = $"HTTP {(int)response.StatusCode}";
            if (codes.Count > 0) status += $", {string.Join(" / ", codes)}";
            var message = $"Outlook rejected the email submission ({status}).";
            if (codes.Contains("ErrorNonExistentMailbox", StringComparer.OrdinalIgnoreCase)) {
                message += " Open Outlook on the web with the connected Microsoft account and check that it opens the intended inbox.";
            } else if (codes.Any(c => c is "MailboxNotEnabledForRESTAPI" or "MailboxNotSupportedForRESTAPI" or "ErrorInvalidUser")) {
                message += " Open Outlook on the web and confirm the connected Microsoft account can open its mailbox.";
            } else if (codes.Contains("ErrorSendAsDenied")) {
                message += " Check that the connected account can send a message using its default sender in Outlook on the web.";
            }
            if (requestId != Guid.Empty) message += $" Microsoft request ID {requestId}.";
            return new HttpRequestException(message, null, response.StatusCode);
        }

        public static IList<string> ValidateSettings() => ValidateSettings(GroundStation.GroundStationConfig.CaptureEmailSettings());

        internal static IList<string> ValidateSettings(EmailDeliverySettings settings) {
            var issues = new List<string>();
            switch (settings.Provider) {
                case EmailProvider.SMTP:
                    if (string.IsNullOrWhiteSpace(settings.Host)) issues.Add("SMTP server is not configured");
                    if (settings.Port == 0) issues.Add("SMTP port is invalid");
                    break;
                case EmailProvider.Gmail:
                case EmailProvider.Outlook:
                    if (settings.Account == null || !EmailAuthentication.Cache(settings.ProfileId, settings.Provider, settings.Account).Exists) {
                        issues.Add(new EmailReconnectRequiredException(settings.Provider).Message);
                        return issues;
                    }
                    break;
                default:
                    issues.Add("Select a supported email provider in Ground Station → Email.");
                    return issues;
            }
            if (settings.Provider != EmailProvider.Outlook && !MailboxAddress.TryParse(settings.From ?? string.Empty, out _)) {
                issues.Add("Email from address is missing or invalid");
            }
            return issues;
        }
    }
}
