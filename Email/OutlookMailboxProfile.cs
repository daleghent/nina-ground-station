using MimeKit;
using Newtonsoft.Json;
using NINA.Core.Utility;
using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.Email {
    internal sealed record OutlookMailboxProfile(string Mail, string[] ProxyAddresses) {
        internal static async Task<string> GetExpectedSenderAsync(HttpClient client, string accessToken,
                bool personalAccount, CancellationToken ct) {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                "https://graph.microsoft.com/v1.0/me?$select=mail,proxyAddresses");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            try {
                using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var profile = JsonConvert.DeserializeObject<OutlookMailboxProfile>(json);
                return profile?.ExpectedSender(personalAccount);
            } catch (HttpRequestException ex) {
                Logger.Warning($"Outlook mailbox address lookup failed ({ex.StatusCode?.ToString() ?? "network error"}).");
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                Logger.Warning("Outlook mailbox address lookup timed out.");
            } catch (JsonException) {
                Logger.Warning("Outlook returned an unreadable mailbox profile.");
            }
            return null;
        }

        private string ExpectedSender(bool personalAccount) {
            // Graph marks the primary SMTP proxy with uppercase SMTP and aliases with lowercase smtp.
            var primary = ProxyAddresses?.FirstOrDefault(p => p?.StartsWith("SMTP:", StringComparison.Ordinal) == true);
            if (!MailboxAddress.TryParse(primary?[5..] ?? Mail ?? string.Empty, out var mailbox) || string.IsNullOrEmpty(mailbox.Domain)) return null;
            if (!personalAccount) return mailbox.Address;

            // Outlook.com can report an external login or a generated account address even when it sends from another alias.
            var domain = mailbox.Domain.ToLowerInvariant();
            if (domain is not ("outlook.com" or "hotmail.com" or "live.com" or "msn.com")) return null;
            if (domain == "outlook.com" && mailbox.LocalPart.StartsWith("outlook_", StringComparison.OrdinalIgnoreCase)) return null;
            return mailbox.Address;
        }
    }
}
