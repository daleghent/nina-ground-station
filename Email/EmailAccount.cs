using System;
using System.IO;
using Newtonsoft.Json;

namespace DaleGhent.NINA.GroundStation.Email {
    public enum EmailProvider { SMTP, Gmail, Outlook }

    // Only this binding is stored in the NINA profile. A fresh cache ID on each sign-in
    // prevents a queued notification from adopting a replacement account.
    internal sealed record EmailAccount(Guid CacheId, string AccountId, string Address, string ClientId,
        string SignInName = null, string ExpectedSender = null);

    internal sealed record EmailClientRegistration(string ClientId, string ClientSecret) {
        internal static readonly string LocalDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NINA", "GroundStation");

        private sealed record Registrations(EmailClientRegistration Gmail, EmailClientRegistration Outlook);

        internal static EmailClientRegistration Load(EmailProvider provider) {
            const string fileName = "email-clients.json";
            var local = Path.Combine(LocalDirectory, fileName);
            var packaged = Path.Combine(Path.GetDirectoryName(typeof(GroundStation).Assembly.Location), fileName);
            foreach (var path in new[] { local, packaged }) {
                if (!File.Exists(path)) continue;
                Registrations registrations;
                try {
                    registrations = JsonConvert.DeserializeObject<Registrations>(File.ReadAllText(path));
                } catch (JsonException) {
                    throw new InvalidOperationException($"Invalid email client registration file: {path}");
                }
                var registration = provider == EmailProvider.Gmail ? registrations?.Gmail : registrations?.Outlook;
                if (!string.IsNullOrWhiteSpace(registration?.ClientId)) return registration;
            }
            throw new InvalidOperationException($"No {provider} desktop client is registered. Install a build with the registration or configure {local}.");
        }
    }
}
